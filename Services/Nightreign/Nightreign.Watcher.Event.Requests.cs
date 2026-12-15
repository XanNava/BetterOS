using System.Collections.Concurrent;
using System.Runtime.Versioning;

using Alexander.Shared;

namespace Alexander.Services.Nightreign;

public sealed partial class GameEventWatcher
{
	private EventRun RunOf(GameEvent gameEvent) {
		if (!runs.TryGetValue(gameEvent.Name, out var run)) {
			run = new EventRun { Samples = store.LoadSamples(gameEvent.Name) };
			runs[gameEvent.Name] = run;
		}

		return run;
	}

	private void CheckEvents(long now) {
		foreach (var gameEvent in config.Events) {
			if (!gameEvent.Enabled) {
				continue;
			}

			var run = RunOf(gameEvent);

			if (now < run.NextCheck) {
				continue;
			}

			var grid = GridOf(gameEvent);
			var signature = SignatureOf(grid);

			if (signature is null) {
				// Not every square has had its turn yet.
				run.NextCheck = now + 200;
				continue;
			}

			run.NextCheck = now + Math.Max(1, gameEvent.Every) * 1000L;

			if (Remembered(run, grid, signature) is { } answer) {
				Apply(gameEvent, run, answer, "remembered");
			} else if (config.Ai && !run.Asking && now >= askPausedUntil) {
				if (WhyStop() is { } why) {
					askPausedUntil = now + 5 * 60 * 1000;
					Report($"The AI isn't asked for now: {why}. Only remembered answers until that changes (checked again in 5 minutes).");
				} else if (store.AsksToday() >= config.MaxAsksPerDay) {
					askPausedUntil = now + 10 * 60 * 1000;
					Report($"The AI has been asked {config.MaxAsksPerDay} times today (the most allowed: /game ai --max). Only remembered answers from here.");
				} else {
					Ask(gameEvent, run, grid, then: null);
				}
			}
		}
	}

	// Why the AI shouldn't be asked now (the usage is about to run out), or
	// null. Looked up at most every 20 s.
	private string? WhyStop() {
		var now = Environment.TickCount64;

		if (stopCheckedAt == long.MinValue || now - stopCheckedAt > 20_000) {
			stopCheckedAt = now;
			stopReason = usage.WhyStop(config.StopAtPercent);
		}

		return stopReason;
	}

	// A grid's signatures end to end; null while a square hasn't been read.
	private byte[]? SignatureOf(string grid) {
		if (!byGrid.TryGetValue(grid, out var indices)) {
			return null;
		}

		var all = new byte[indices.Length * SquareSignature.Length];

		for (var cell = 0; cell < indices.Length; cell++) {
			if (squares[indices[cell]].Signature is not { } signature) {
				return null;
			}

			signature.CopyTo(all, cell * SquareSignature.Length);
		}

		return all;
	}

	// The answer of the remembered moment that looks most like this one, if
	// one is close enough.
	private bool? Remembered(EventRun run, string grid, byte[] signature) {
		GameEventSample? nearest = null;
		var least = double.MaxValue;

		foreach (var sample in run.Samples) {
			if (sample.Grid != grid || sample.Size != side) {
				continue;
			}

			var distance = SquareSignature.Distance(sample.Bytes, signature);

			if (distance < least) {
				least = distance;
				nearest = sample;
			}
		}

		return nearest is not null && least <= options.Tolerance ? nearest.Answer : null;
	}

	// The grid's squares as they are right now, in full.
	private SquareBundle? Snapshot(string grid) {
		if (capture is null || !byGrid.TryGetValue(grid, out var indices)) {
			return null;
		}

		capture.Refresh();

		if (!capture.HasContent) {
			return null;
		}

		var pixels = new Dictionary<int, byte[]>();
		var frame = capture.Frames;

		capture.Read(indices.Distinct().ToList(), (index, rgb) => {
			pixels[index] = rgb;
			squares[index].Signature = SquareSignature.Of(rgb, side, side);
			squares[index].ReadFrame = frame;
			reads++;
			Draw(squares[index].Rect, rgb);
		});

		return indices.All(pixels.ContainsKey)
			? new SquareBundle(grid, side, [.. indices.Select(index => pixels[index])])
			: null;
	}

	private void Remember(GameEvent gameEvent, EventRun run, SquareBundle bundle, bool answer, string source) {
		run.Samples.Add(new GameEventSample {
			Grid = bundle.Grid,
			Size = bundle.Side,
			Answer = answer,
			Source = source,
			At = DateTime.Now,
			Data = Convert.ToBase64String(bundle.Signature())
		});

		store.SaveSamples(gameEvent.Name, run.Samples);
	}

	// Sends the squares to the judge; the answer comes back on this thread.
	private void Ask(GameEvent gameEvent, EventRun run, string grid, Action<JudgeReply>? then) {
		var bundle = Snapshot(grid);

		if (bundle is null) {
			then?.Invoke(new JudgeReply(null, "The squares haven't been read yet."));
			return;
		}

		run.Asking = true;
		store.CountAsk();

		var client = config.Client;
		var token = stop.Token;

		_ = Task.Run(async () => {
			JudgeReply reply;
			var failed = false;

			try {
				reply = await judge.AskAsync(gameEvent.Question, bundle, client, token);
			}
			catch (OperationCanceledException) {
				return;
			}
			catch (Exception exception) {
				reply = new JudgeReply(null, exception.Message);
				failed = true;
			}

			finished.Enqueue(() => {
				run.Asking = false;

				if (reply.Answer is { } answer) {
					Remember(gameEvent, run, bundle, answer, "ai");
					Apply(gameEvent, run, answer, "AI");
				} else if (then is null) {
					// Asked by itself and got nothing: not again for a while.
					askPausedUntil = Environment.TickCount64 + (failed ? 5 : 1) * 60 * 1000;
					Report(failed
						? $"{gameEvent.Name}: the AI couldn't be asked ({reply.Text}). Trying again in 5 minutes."
						: $"{gameEvent.Name}: the AI answered neither yes nor no (\"{Short(reply.Text)}\").");
				}

				then?.Invoke(reply);
			});
		}, token);
	}

	private void Apply(GameEvent gameEvent, EventRun run, bool answer, string source) {
		run.Source = source;

		if (run.State == answer) {
			return;
		}

		var first = run.State is null;
		run.State = answer;
		run.Since = DateTime.Now;

		// "Not happening" as the first thing known isn't news.
		if (first && !answer) {
			return;
		}

		Report($"{gameEvent.Name}: {(answer ? "yes" : "no")} ({source})");
		store.LogEvent($"{gameEvent.Name} {(answer ? "yes" : "no")} {source}");

		var command = answer ? gameEvent.OnYes : gameEvent.OnNo;

		if (!string.IsNullOrWhiteSpace(command)) {
			RunCommand(gameEvent.Name, command);
		}
	}

	private void RunCommand(string name, string command) {
		var token = stop.Token;

		_ = Task.Run(async () => {
			try {
				var result = await ShellCommandRunner.RunShellCommandAsync(
					command,
					Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
					line => log.WriteLine($"[game] {name}: {line}"),
					line => log.WriteLine($"[game] {name}: ERROR: {line}"),
					token);

				Report($"{name}: ran its command (exit {result.ExitCode}).");
			}
			catch (OperationCanceledException) {
				// Stopped.
			}
			catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception) {
				Report($"{name}: its command failed to run: {exception.Message}");
			}
		}, token);
	}

	// --- requests ----------------------------------------------------------------------

	private GameEventRequest? PendingRequest() {
		return config.Request is { } request
			&& request.Id != handledRequest
			&& DateTime.UtcNow - request.At < TimeSpan.FromSeconds(90)
				? request
				: null;
	}

	private void HandleRequest() {
		if (PendingRequest() is not { } request) {
			return;
		}

		var id = request.Id;
		handledRequest = id;

		if (config.Find(request.Event) is not { } gameEvent) {
			Finish(id, false, $"No event named '{request.Event}'.");
			return;
		}

		var run = RunOf(gameEvent);
		var grid = GridOf(gameEvent);

		switch (request.Kind) {
			case "label":
				if (Snapshot(grid) is not { } bundle) {
					Finish(id, false, "The squares couldn't be read.");
					return;
				}

				Remember(gameEvent, run, bundle, request.Answer, "you");
				Apply(gameEvent, run, request.Answer, "you");

				Finish(id, true,
					$"Remembered: {gameEvent.Name} = {(request.Answer ? "yes" : "no")} on {bundle.Squares.Count} squares " +
					$"({run.Samples.Count(sample => sample.Answer)} yes, {run.Samples.Count(sample => !sample.Answer)} no remembered).");
				break;

			case "ask":
				if (run.Asking) {
					Finish(id, false, "It's being asked already.");
					return;
				}

				if (WhyStop() is { } stopped) {
					Finish(id, false, $"Not asked: {stopped}.");
					return;
				}

				Ask(gameEvent, run, grid, reply => Finish(id, reply.Answer is not null,
					reply.Answer is { } answer
						? $"{gameEvent.Name}: {(answer ? "yes" : "no")} (AI, on {SquareSettings.CountOf(grid)} squares; {reply.Usage})"
						: $"{gameEvent.Name}: no yes-or-no answer (\"{Short(reply.Text)}\")."));
				break;

			case "calibrate":
				if (WhyStop() is { } halted) {
					Finish(id, false, $"Not calibrated: {halted}.");
					return;
				}

				Calibrate(gameEvent, run, id);
				break;

			default:
				Finish(id, false, $"Unknown request '{request.Kind}'.");
				break;
		}
	}

	// Fewest squares that still get the answer the most squares get: every
	// level is taken from the same frame, then the judge is asked from the
	// most down, stopping at the first level it answers differently.
	private void Calibrate(GameEvent gameEvent, EventRun run, string id) {
		if (capture is null) {
			Finish(id, false, "The squares couldn't be read.");
			return;
		}

		var levels = SquareSettings.LevelsUpTo(options.Grid);
		var all = new List<PixelRect>();
		var ranges = new List<(string Grid, int Start, int Count)>();

		foreach (var level in levels) {
			var rects = RectsOf(level);
			ranges.Add((level, all.Count, rects.Count));
			all.AddRange(rects);
		}

		var pixels = new Dictionary<int, byte[]>();

		try {
			capture.SetRegions(all);

			for (var attempt = 0; attempt < 20 && !capture.HasContent; attempt++) {
				capture.Refresh();

				if (!capture.HasContent) {
					Wait(50);
				}
			}

			capture.Read([.. Enumerable.Range(0, all.Count)], (index, rgb) => pixels[index] = rgb);
		}
		catch (CaptureException exception) {
			Finish(id, false, exception.Message);
			throw;
		}

		// Back to the usual squares.
		capture.SetRegions([.. squares.Select(square => square.Rect)]);

		foreach (var square in squares) {
			square.ReadFrame = -1;
		}

		if (pixels.Count != all.Count) {
			Finish(id, false, "The squares couldn't be read.");
			return;
		}

		// Most squares first.
		var bundles = ranges
			.Select(range => new SquareBundle(range.Grid, side, [.. Enumerable.Range(range.Start, range.Count).Select(index => pixels[index])]))
			.Reverse()
			.ToList();

		run.Asking = true;

		var client = config.Client;
		var most = config.MaxAsksPerDay;
		var stopAt = config.StopAtPercent;
		var token = stop.Token;

		_ = Task.Run(async () => {
			var asked = new List<(SquareBundle Bundle, bool Answer)>();
			bool? reference = null;
			var chosen = bundles[0].Grid;
			string? problem = null;

			try {
				foreach (var bundle in bundles) {
					if (store.AsksToday() >= most) {
						problem = $"Stopped: the AI has been asked {most} times today.";
						break;
					}

					if (usage.WhyStop(stopAt) is { } why) {
						problem = $"Stopped: {why}.";
						break;
					}

					store.CountAsk();
					var reply = await judge.AskAsync(gameEvent.Question, bundle, client, token);

					if (reply.Answer is not { } answer) {
						problem = $"The AI answered neither yes nor no on {bundle.Squares.Count} squares (\"{Short(reply.Text)}\").";
						break;
					}

					asked.Add((bundle, answer));

					if (reference is null) {
						reference = answer;
					} else if (answer != reference) {
						break;
					}

					chosen = bundle.Grid;
				}
			}
			catch (OperationCanceledException) {
				return;
			}
			catch (Exception exception) {
				problem = $"The AI couldn't be asked: {exception.Message}";
			}

			finished.Enqueue(() => {
				run.Asking = false;

				foreach (var (bundle, answer) in asked) {
					Remember(gameEvent, run, bundle, answer, "ai");
				}

				if (reference is not { } said) {
					Finish(id, false, problem ?? "The AI wasn't asked.");
					return;
				}

				store.Update(saved => {
					if (saved.Find(gameEvent.Name) is { } found) {
						found.Grid = chosen;
					}
				});

				Finish(id, true,
					$"{gameEvent.Name}: the AI said {(said ? "yes" : "no")} on {bundles[0].Squares.Count} squares, " +
					$"and still on {SquareSettings.CountOf(chosen)} - it's judged on {SquareSettings.CountOf(chosen)} ({chosen}) from now on. " +
					$"{asked.Count} AI request{(asked.Count == 1 ? "" : "s")}." +
					(said ? "" : " It said no throughout: calibrate while it's happening for this to mean much.") +
					(problem is null ? "" : " " + problem));
			});
		}, token);
	}

	// The answer to a request, for the Shell that made it.
	private void Finish(string id, bool ok, string message) {
		requestId = id;
		requestOk = ok;
		requestMessage = message;

		screen.Signal(ok);
		Publish(force: true);
	}

	// --- telling ---------------------------------------------------------------------

	private void Report(string message) {
		var line = $"[game] {message}";

		try {
			output.WriteLine(line);
		}
		catch (Exception) {
			// The window it wrote to is gone.
		}

		log.WriteLine(line);
	}

	private static string Short(string text) {
		var line = text.ReplaceLineEndings(" ").Trim();
		return line.Length <= 80 ? line : line[..80] + "...";
	}

	private void Publish(bool force = false) {
		var now = Environment.TickCount64;

		if (!force && now < nextPublish) {
			return;
		}

		nextPublish = now + 300;

		var status = new GameEventsStatus {
			Owner = Environment.ProcessId,
			At = DateTime.UtcNow,
			Phase = phase,
			Error = error,
			Width = window.Client.Width,
			Height = window.Client.Height,
			Size = side,
			PeriodMs = options.PeriodMs,
			Grid = options.Grid,
			Ai = config.Ai,
			AsksToday = store.AsksToday(),
			MaxAsks = config.MaxAsksPerDay,
			Stopped = config.Ai ? stopReason : null,
			Frames = capture?.Frames ?? 0,
			Reads = reads,
			Recording = recording ? recorder.Folder : null,
			RecordProblem = config.Record ? recordProblem : null,
			RecordedFrames = recordedFrames,
			RequestId = requestId,
			RequestOk = requestOk,
			RequestMessage = requestMessage
		};

		if (phase == "watching" && window.Client.Width > 0 && window.Client.Height > 0) {
			foreach (var square in squares) {
				status.Squares.Add(new SquareStatus {
					X = (square.Rect.X - window.Client.X + square.Rect.Width / 2.0) / window.Client.Width,
					Y = (square.Rect.Y - window.Client.Y + square.Rect.Height / 2.0) / window.Client.Height,
					Size = square.Rect.Height / (double)window.Client.Height,
					Colors = square.Signature is { } signature ? SquareSignature.Hex(signature) : ""
				});
			}
		}

		foreach (var gameEvent in config.Events) {
			runs.TryGetValue(gameEvent.Name, out var run);

			status.Events.Add(new GameEventStatus {
				Name = gameEvent.Name,
				Enabled = gameEvent.Enabled,
				Grid = GridOf(gameEvent),
				Calibrated = gameEvent.Grid is not null,
				Every = gameEvent.Every,
				State = run?.State,
				Since = run?.Since,
				Source = run?.Source,
				Asking = run?.Asking ?? false,
				Yes = run?.Samples.Count(sample => sample.Answer) ?? 0,
				No = run?.Samples.Count(sample => !sample.Answer) ?? 0
			});
		}

		shared.Write(status);
	}
}
