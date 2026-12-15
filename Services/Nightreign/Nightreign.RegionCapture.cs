using System.Runtime.Versioning;

namespace Alexander.Services.Nightreign;

// Pixels, in screen coordinates.
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

public sealed class CaptureException(string message, int result = 0)
	: Exception(result == 0 ? message : $"{message} (0x{result:X8})") {

	public int Result => result;
}

// Reads small squares of one screen, the cheap way:
//   - the screen comes from DXGI desktop duplication: the picture the
//     compositor already has, on the graphics card. Nothing is drawn, and
//     the game's process isn't touched;
//   - when a new frame is there, only the squares are copied (on the card)
//     into one small "atlas" texture - the full frame is never copied or
//     brought to memory;
//   - only the squares asked for are read back from the atlas.
// A frame is asked for only when a square is due (Refresh), and when the
// screen hasn't changed since, nothing is copied at all.
// Not thread-safe: one thread uses it.
[SupportedOSPlatform("windows")]
internal sealed unsafe class RegionCapture : IDisposable {
	private const int SlotsPerRow = 16;

	private IntPtr device, context, output, duplication, atlas;
	private CaptureNative.RECT bounds;
	private PixelRect[] slots = [];
	private int slotSize = 1;
	private bool bgra = true;
	private bool first = true;

	private RegionCapture() { }

	// Frames taken from the screen so far (each one refreshed every square).
	public long Frames { get; private set; }

	// False until the first frame has been copied for the current squares.
	public bool HasContent { get; private set; }

	public PixelRect Screen => new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);

	public delegate void SlotReader(int slot, byte* pixels, int stride, int width, int height, bool bgra);

	// The screen that shows this point (the middle of the game's window).
	public static RegionCapture Open(int screenX, int screenY) {
		var capture = new RegionCapture();
		var factory = IntPtr.Zero;
		var adapter = IntPtr.Zero;
		var found = IntPtr.Zero;

		try {
			var hr = CaptureNative.CreateFactory(out factory);

			if (hr < 0) {
				throw new CaptureException("DXGI isn't available", hr);
			}

			for (uint adapterIndex = 0; found == IntPtr.Zero; adapterIndex++) {
				if (CaptureNative.Enumerate(factory, adapterIndex, out adapter) < 0) {
					break;
				}

				for (uint outputIndex = 0; ; outputIndex++) {
					if (CaptureNative.Enumerate(adapter, outputIndex, out var candidate) < 0) {
						break;
					}

					if (CaptureNative.GetOutputDesc(candidate, out var desc) >= 0
						&& desc.AttachedToDesktop != 0
						&& screenX >= desc.DesktopCoordinates.Left && screenX < desc.DesktopCoordinates.Right
						&& screenY >= desc.DesktopCoordinates.Top && screenY < desc.DesktopCoordinates.Bottom) {

						found = candidate;
						capture.bounds = desc.DesktopCoordinates;
						break;
					}

					CaptureNative.Release(ref candidate);
				}

				if (found == IntPtr.Zero) {
					CaptureNative.Release(ref adapter);
				}
			}

			if (found == IntPtr.Zero) {
				throw new CaptureException("No screen shows the game's window");
			}

			hr = CaptureNative.CreateDevice(adapter, out capture.device, out capture.context);

			if (hr < 0) {
				throw new CaptureException("Couldn't open the graphics card", hr);
			}

			hr = CaptureNative.QueryInterface(found, CaptureNative.Output1, out capture.output);

			if (hr < 0) {
				throw new CaptureException("This screen can't be duplicated", hr);
			}

			capture.Duplicate();
			return capture;
		}
		catch {
			capture.Dispose();
			throw;
		}
		finally {
			CaptureNative.Release(ref found);
			CaptureNative.Release(ref adapter);
			CaptureNative.Release(ref factory);
		}
	}

	// Which squares to keep: slot n is rects[n]. Parts off this screen are
	// cut away (a square wholly off it reads as nothing).
	public void SetRegions(IReadOnlyList<PixelRect> rects) {
		var local = new PixelRect[rects.Count];
		var width = bounds.Right - bounds.Left;
		var height = bounds.Bottom - bounds.Top;
		var largest = 1;

		for (var index = 0; index < local.Length; index++) {
			var rect = rects[index];
			var left = Math.Clamp(rect.X - bounds.Left, 0, width);
			var top = Math.Clamp(rect.Y - bounds.Top, 0, height);
			var right = Math.Clamp(rect.X - bounds.Left + rect.Width, 0, width);
			var bottom = Math.Clamp(rect.Y - bounds.Top + rect.Height, 0, height);

			local[index] = new PixelRect(left, top, right - left, bottom - top);
			largest = Math.Max(largest, Math.Max(right - left, bottom - top));
		}

		if (local.AsSpan().SequenceEqual(slots)) {
			return;
		}

		slots = local;
		slotSize = largest;
		HasContent = false;

		// A new duplication hands over the whole screen as its first frame -
		// otherwise squares that moved would wait for the screen to change.
		CaptureNative.Release(ref atlas);
		CaptureNative.Release(ref duplication);
		Duplicate();
	}

	// Takes the newest frame, if the screen changed since the last one, and
	// copies every square from it into the atlas. True when it did.
	public bool Refresh() {
		if (slots.Length == 0) {
			return false;
		}

		// The first frame of a duplication can take a moment to arrive.
		var hr = CaptureNative.AcquireNextFrame(duplication, first ? 250u : 0u, out var resource);
		first = false;

		if (hr == CaptureNative.WaitTimeout) {
			return false;
		}

		if (hr < 0) {
			throw new CaptureException("The screen capture was lost", hr);
		}

		var texture = IntPtr.Zero;

		try {
			hr = CaptureNative.QueryInterface(resource, CaptureNative.Texture2D, out texture);

			if (hr < 0) {
				throw new CaptureException("The frame isn't a texture", hr);
			}

			var desc = CaptureNative.GetTextureDesc(texture);

			if (atlas == IntPtr.Zero) {
				CreateAtlas(desc.Format);
			}

			for (var index = 0; index < slots.Length; index++) {
				var slot = slots[index];
				var right = Math.Min(slot.X + slot.Width, (int)desc.Width);
				var bottom = Math.Min(slot.Y + slot.Height, (int)desc.Height);

				if (right <= slot.X || bottom <= slot.Y) {
					continue;
				}

				CaptureNative.CopyRegion(
					context,
					atlas,
					(uint)(index % SlotsPerRow * slotSize),
					(uint)(index / SlotsPerRow * slotSize),
					texture,
					new CaptureNative.Box {
						Left = (uint)slot.X,
						Top = (uint)slot.Y,
						Front = 0,
						Right = (uint)right,
						Bottom = (uint)bottom,
						Back = 1
					});
			}
		}
		finally {
			CaptureNative.Release(ref texture);
			CaptureNative.Release(ref resource);
			CaptureNative.ReleaseFrame(duplication);
		}

		Frames++;
		HasContent = true;
		return true;
	}

	// Brings the atlas to memory once and hands each asked-for square to
	// reader. Squares off the screen are skipped.
	public void Read(IReadOnlyList<int> which, SlotReader reader) {
		if (!HasContent || atlas == IntPtr.Zero || which.Count == 0) {
			return;
		}

		var hr = CaptureNative.Map(context, atlas, out var mapped);

		if (hr < 0) {
			throw new CaptureException("Couldn't read the squares back", hr);
		}

		try {
			var data = (byte*)mapped.Data;

			foreach (var index in which) {
				var slot = slots[index];

				if (slot.Width <= 0 || slot.Height <= 0) {
					continue;
				}

				var pixels = data
					+ (long)(index / SlotsPerRow * slotSize) * mapped.RowPitch
					+ (long)(index % SlotsPerRow * slotSize) * 4;

				reader(index, pixels, (int)mapped.RowPitch, slot.Width, slot.Height, bgra);
			}
		}
		finally {
			CaptureNative.Unmap(context, atlas);
		}
	}

	public void Dispose() {
		CaptureNative.Release(ref atlas);
		CaptureNative.Release(ref duplication);
		CaptureNative.Release(ref output);
		CaptureNative.Release(ref context);
		CaptureNative.Release(ref device);
	}

	private void Duplicate() {
		var hr = CaptureNative.DuplicateOutput(output, device, out duplication);

		if (hr < 0) {
			throw new CaptureException("Couldn't start duplicating the screen", hr);
		}

		first = true;
	}

	// A staging texture (usage 3, CPU read 0x20000) in the frame's format,
	// one slot per square.
	private void CreateAtlas(int format) {
		bgra = format switch {
			CaptureNative.FormatBgra or CaptureNative.FormatBgraSrgb => true,
			CaptureNative.FormatRgba or CaptureNative.FormatRgbaSrgb => false,
			_ => throw new CaptureException($"The screen's pixel format ({format}) isn't one this reads")
		};

		var rows = (slots.Length + SlotsPerRow - 1) / SlotsPerRow;

		var hr = CaptureNative.CreateTexture(
			device,
			new CaptureNative.TextureDesc {
				Width = (uint)(Math.Min(slots.Length, SlotsPerRow) * slotSize),
				Height = (uint)(Math.Max(1, rows) * slotSize),
				MipLevels = 1,
				ArraySize = 1,
				Format = format,
				SampleCount = 1,
				SampleQuality = 0,
				Usage = 3,
				BindFlags = 0,
				CpuAccessFlags = 0x20000,
				MiscFlags = 0
			},
			out atlas);

		if (hr < 0) {
			throw new CaptureException("Couldn't make the squares' texture", hr);
		}
	}
}
