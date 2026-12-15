using System.Runtime.Versioning;

using Alexander.Contracts;
using Alexander.Graphics;
using Alexander.Services.Desktop;
using Alexander.Services.Contracts;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Services.Nightreign;

// The composition root of the game-events module: the one place that knows
// which class stands behind which interface. Everything else takes what it
// needs through its constructor, so moving the module onto another
// container is rewriting this file and nothing else:
//
//   IGameEventStore  <- GameEventStore     (AppPaths)
//   IGameScreen      <- WindowsGameScreen  ()
//   IEventJudge      <- AiEventJudge       (IAiClient)
//   IUsageGuard      <- AiUsageGuard       (AiPricing)
//   ISquareRecorder  <- SpoolRecorder      (IAppLog)
//   IRecordingEncoder <- SquareEncoder     (IGameEventStore, ISquareRecorder, IDesktop, IAppLog, IOutputWriter)
//   GameEventWatcher                       (IGameEventStore, IGameScreen, IEventJudge, IUsageGuard, ISquareRecorder, IOutputWriter, IAppLog)
//   IServiceWorkerSource <- GameServiceWorkerSource (IGameEvents, IRecordingEncoder, IGameEventStore)
//   IDesktopAnnotator    <- GameDesktopAnnotator    (IGameEventStore, IGameEvents)
//   IGameEvents      <- the same GameEventWatcher
//   IServiceCommandLayer   <- GameEventCommandLayer  (IGameEvents, GameEventWatcher, IRecordingEncoder, IOutputWriter)
//   IServiceViewProvider   <- GameEventViewProvider  (IGameEvents, IRecordingEncoder)
//
// Needs IDesktop (Services\Desktop, AddAlexanderDesktop) registered too.
//
// All single instances; the watcher is disposed with the container (that
// stops its thread and lets the screen go).
public static class NightreignServiceCollectionExtensions {
	public static IServiceCollection AddAlexanderNightreign(this IServiceCollection services) {
		// Desktop duplication and user32 are Windows only: elsewhere /game
		// and its tab simply aren't there.
		if (!OperatingSystem.IsWindows()) {
			return services;
		}

		return Register(services);
	}

	[SupportedOSPlatform("windows")]
	private static IServiceCollection Register(IServiceCollection services) {
		services.AddSingleton<IGameEventStore, GameEventStore>();
		services.AddSingleton<IGameScreen, WindowsGameScreen>();
		services.AddSingleton<IEventJudge, AiEventJudge>();
		services.AddSingleton<IUsageGuard, AiUsageGuard>();
		services.AddSingleton<ISquareRecorder, SpoolRecorder>();
		services.AddSingleton<IRecordingEncoder, SquareEncoder>();
		services.AddSingleton<GameEventWatcher>();
		services.AddSingleton<IGameEvents>(provider => provider.GetRequiredService<GameEventWatcher>());

		services.AddSingleton<IServiceCommandLayer, GameEventCommandLayer>();
		services.AddSingleton<IServiceViewProvider, GameEventViewProvider>();

		// The capture and the encoder, listed with the other services.
		services.AddSingleton<IServiceWorkerSource, GameServiceWorkerSource>();
		services.AddSingleton<IDesktopAnnotator, GameDesktopAnnotator>();

		return services;
	}
}
