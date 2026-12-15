using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Alexander.Services.AI;

// Saved API keys are encrypted with Windows' per-user data protection
// (DPAPI, CryptProtectData): only this Windows account on this PC can
// decrypt them, so clients.json is useless if copied, synced or shared.
// Stored as "dpapi:<base64>". Off Windows there's nothing comparable built
// in, so keys stay as they were (plain) there.
public static class KeyProtection {
	private const string Prefix = "dpapi:";

	// Mixed in so other programs' DPAPI blobs can't be passed off as ours.
	private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Alexander.AiClient.ApiKey.v1");

	public static bool IsAvailable => OperatingSystem.IsWindows();

	public static bool IsProtected(string? value) {
		return value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);
	}

	public static string Protect(string secret) {
		if (!OperatingSystem.IsWindows()) {
			throw new PlatformNotSupportedException("Key encryption needs Windows.");
		}

		return Prefix + Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(secret), protect: true));
	}

	// Throws when it can't be decrypted here (another account or PC).
	public static string Unprotect(string stored) {
		if (!IsProtected(stored)) {
			throw new FormatException("Not an encrypted key.");
		}

		if (!OperatingSystem.IsWindows()) {
			throw new PlatformNotSupportedException("This key was encrypted on Windows and can only be read there.");
		}

		return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(stored[Prefix.Length..]), protect: false));
	}

	private static byte[] Transform(byte[] data, bool protect) {
		var input = Blob.From(data);
		var entropy = Blob.From(Entropy);
		var output = default(Blob);

		try {
			// CRYPTPROTECT_UI_FORBIDDEN: never show a prompt.
			var ok = protect
				? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output)
				: CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output);

			if (!ok) {
				throw new Win32Exception(Marshal.GetLastWin32Error(), protect ? "Couldn't encrypt the key." : "Couldn't decrypt the key on this Windows account.");
			}

			var result = new byte[output.Size];
			Marshal.Copy(output.Data, result, 0, output.Size);
			return result;
		}
		finally {
			input.Free();
			entropy.Free();

			if (output.Data != IntPtr.Zero) {
				// Wipe the plaintext copy before giving the memory back.
				if (!protect) {
					Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
				}

				LocalFree(output.Data);
			}
		}
	}

	private const int UiForbidden = 0x1;

	[StructLayout(LayoutKind.Sequential)]
	private struct Blob {
		public int Size;
		public IntPtr Data;

		public static Blob From(byte[] bytes) {
			var blob = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(Math.Max(1, bytes.Length)) };
			Marshal.Copy(bytes, 0, blob.Data, bytes.Length);
			return blob;
		}

		public void Free() {
			if (Data != IntPtr.Zero) {
				Marshal.Copy(new byte[Size], 0, Data, Size);
				Marshal.FreeHGlobal(Data);
				Data = IntPtr.Zero;
			}
		}
	}

	[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CryptProtectData(ref Blob dataIn, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);

	[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);

	[DllImport("kernel32.dll")]
	private static extern IntPtr LocalFree(IntPtr memory);
}
