using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json.Nodes;

using Alexander.Services.AI;

namespace Alexander.Services.Nightreign;

// The squares of one moment, as they're shown to a judge: side x side RGB
// pixels a square, in the grid's order (left to right, top to bottom).
public sealed record SquareBundle(string Grid, int Side, IReadOnlyList<byte[]> Squares) {
	// Every square's signature, end to end - what's remembered and compared.
	public byte[] Signature() {
		var all = new byte[Squares.Count * SquareSignature.Length];

		for (var index = 0; index < Squares.Count; index++) {
			SquareSignature.Of(Squares[index], Side, Side).CopyTo(all, index * SquareSignature.Length);
		}

		return all;
	}

	// One picture: the squares side by side as they lie on the screen, a
	// thin dark line between them.
	public byte[] ToPng() {
		const int gap = 2;
		var (columns, rows) = SquareSettings.ParseGrid(Grid);
		var width = columns * Side + (columns - 1) * gap;
		var height = rows * Side + (rows - 1) * gap;
		var rgb = new byte[width * height * 3];

		Array.Fill(rgb, (byte)24);

		for (var index = 0; index < Squares.Count && index < columns * rows; index++) {
			var left = index % columns * (Side + gap);
			var top = index / columns * (Side + gap);
			var square = Squares[index];

			for (var y = 0; y < Side; y++) {
				Buffer.BlockCopy(square, y * Side * 3, rgb, ((top + y) * width + left) * 3, Side * 3);
			}
		}

		return Png.Encode(rgb, width, height);
	}
}

// yes, no, or (Answer null) something else - Text is what was said.
public sealed record JudgeReply(bool? Answer, string Text, string? Usage = null);

// Answers an event's question about a bundle of squares with yes or no.
// The AI is one; a test gives a fake.
public interface IEventJudge {
	Task<JudgeReply> AskAsync(string question, SquareBundle bundle, string? clientId, CancellationToken cancellationToken);
}

// Through the AI client, so under its rules: limits and the daily cap are
// checked first, nothing is retried, the cost is added to the spend. One
// request an answer; needs a Claude client (it's sent as a tool round with
// no tools - the only way in that takes a picture).
internal sealed class AiEventJudge(IAiClient ai) : IEventJudge {
	private const string System =
		"You are shown one image from a video game and asked one question about it. " +
		"Reply with exactly one word: yes or no. No other words, no punctuation.";

	public async Task<JudgeReply> AskAsync(string question, SquareBundle bundle, string? clientId, CancellationToken cancellationToken) {
		var (columns, rows) = SquareSettings.ParseGrid(bundle.Grid);

		var prompt =
			$"The image is not a whole screenshot: it is {columns * rows} small squares " +
			$"({columns} across, {rows} down) cut from evenly spaced places of one frame of the game " +
			"Elden Ring Nightreign, laid side by side in the positions they have on the screen. " +
			"Judge from what the squares show.\n\n" +
			$"Question: {question}\n\nAnswer yes or no.";

		var messages = new JsonArray {
			new JsonObject {
				["role"] = "user",
				["content"] = new JsonArray {
					new JsonObject {
						["type"] = "image",
						["source"] = new JsonObject {
							["type"] = "base64",
							["media_type"] = "image/png",
							["data"] = Convert.ToBase64String(bundle.ToPng())
						}
					},
					new JsonObject {
						["type"] = "text",
						["text"] = prompt
					}
				}
			}
		};

		var round = await ai.SendToolRoundAsync(clientId, System, messages, [], noMoreTools: false, cancellationToken);
		var text = round.Usage.Text.Trim();

		return new JudgeReply(
			Parse(text),
			text,
			$"{round.Usage.Model}: {round.Usage.InputTokens ?? 0:N0} tokens in, {round.Usage.OutputTokens ?? 0:N0} out");
	}

	// yes / true, no / false; anything else is no answer.
	public static bool? Parse(string text) {
		var word = new string([.. text.Trim().TakeWhile(char.IsLetter)]).ToLowerInvariant();

		return word switch {
			"yes" or "true" => true,
			"no" or "false" => false,
			_ => null
		};
	}
}

// The least PNG there is: 8-bit RGB, no filtering, one compressed block.
internal static class Png {
	private static readonly uint[] Table = MakeTable();

	public static byte[] Encode(byte[] rgb, int width, int height) {
		using var raw = new MemoryStream();

		using (var zlib = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true)) {
			for (var y = 0; y < height; y++) {
				zlib.WriteByte(0);
				zlib.Write(rgb, y * width * 3, width * 3);
			}
		}

		var header = new byte[13];
		BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
		BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
		header[8] = 8;
		header[9] = 2;

		using var png = new MemoryStream();
		png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
		Chunk(png, "IHDR", header);
		Chunk(png, "IDAT", raw.ToArray());
		Chunk(png, "IEND", []);
		return png.ToArray();
	}

	private static void Chunk(Stream png, string type, byte[] data) {
		Span<byte> number = stackalloc byte[4];
		var name = System.Text.Encoding.ASCII.GetBytes(type);

		BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
		png.Write(number);
		png.Write(name);
		png.Write(data);

		var crc = 0xFFFFFFFFu;

		foreach (var value in name) {
			crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
		}

		foreach (var value in data) {
			crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
		}

		BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
		png.Write(number);
	}

	private static uint[] MakeTable() {
		var table = new uint[256];

		for (uint index = 0; index < 256; index++) {
			var value = index;

			for (var bit = 0; bit < 8; bit++) {
				value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
			}

			table[index] = value;
		}

		return table;
	}
}
