using osu.Framework.Allocation;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Overlays;
using osu.Game.Performance;
using osu.Game.Rulesets.O2Lazer.Import;
using osu.Game.Screens.Play;
using NativeSongSelect = osu.Game.Screens.Select.SongSelect;

namespace osu.Game.Rulesets.O2Lazer.Configuration;

// The native settings loader is the composition boundary; UI construction never receives a database.
public partial class O2JamSettingsSubsection
{
    [BackgroundDependencyLoader]
    private void load(GameHost host, RealmAccess realm, INotificationOverlay? notifications = null,
                      IWorkingBeatmapCache? workingBeatmaps = null, BeatmapDifficultyCache? difficultyCache = null,
                      ILocalUserPlayInfo? localUserPlayInfo = null, IHighPerformanceSessionManager? highPerformanceSessionManager = null,
                      OsuGame? game = null)
    {
        var rulesetConfig = (O2JamRulesetConfigManager)Config;
        O2JamLibraryUiState readUiState()
        {
            if (game?.ScreenStack?.CurrentScreen is not NativeSongSelect songSelect)
                return O2JamLibraryUiState.OutsideSongSelect;
            return songSelect.IsFiltering || songSelect.Alpha < 1
                ? O2JamLibraryUiState.SongSelectBusy : O2JamLibraryUiState.SongSelectReady;
        }

        var session = O2JamLibrarySettingsSession.Get(rulesetConfig,
            () => new O2JamRealmLibraryBackend(realm, host.Storage, workingBeatmaps, difficultyCache,
                new O2JamLibraryWorkGate(
                    () => (localUserPlayInfo != null && localUserPlayInfo.PlayingState.Value != LocalUserPlayingState.NotPlaying)
                          || highPerformanceSessionManager?.IsSessionActive == true,
                    action => host.UpdateThread.Scheduler.Add(action),
                    game == null ? null : readUiState,
                    action => host.UpdateThread.Scheduler.AddDelayed(action, 16))), notifications);
        initialiseLibrarySettings(rulesetConfig, session);
    }
}
