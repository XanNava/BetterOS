using System.Text;

namespace Alexander.Shell;

// Reads a secret (an API key) from the console without showing it: each
// character is a *, Backspace works, Esc cancels (returns null). Pasting
// works too - it arrives as keystrokes. With input redirected there's no
// way to hide it, so it's a plain line read.
internal static class ConsoleSecret {
	public static string? Read(string prompt) {
		Console.Write(prompt);

		try {
			var secret = new StringBuilder();

			while (true) {
				var key = Console.ReadKey(intercept: true);

				switch (key.Key) {
				case ConsoleKey.Enter:
					Console.WriteLine();
					return secret.ToString();
				case ConsoleKey.Escape:
					Console.WriteLine();
					return null;
				case ConsoleKey.Backspace:
					if (secret.Length > 0) {
						secret.Length--;
						Console.Write("\b \b");
					}

					break;
				default:
					if (!char.IsControl(key.KeyChar)) {
						secret.Append(key.KeyChar);
						Console.Write('*');
					}

					break;
				}
			}
		}
		catch (InvalidOperationException) {
			// Redirected input: nothing to hide it from.
			return Console.ReadLine();
		}
	}
}
