// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// This file is partly modified by GooGuTeam.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using osu.Framework.Allocation;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Localisation;
using osu.Game.Online;
using osu.Game.Online.API;
using osu.Game.Online.Multiplayer;
using osu.Game.Online.Rooms;
using osu.Game.Online.Spectator;
using osu.Game.Overlays;
using osu.Game.Overlays.Notifications;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Scoring;
using osu.Game.Rulesets.UI;
using osu.Game.Scoring;
using osu.Game.Screens.Ranking;

namespace osu.Game.Screens.Play
{
    /// <summary>
    /// A player instance which supports submitting scores to third-party osu!lazer servers when configured,
    /// while keeping scores purely local when online record sending is disabled.
    /// </summary>
    public abstract partial class SubmittingPlayer : Player
    {
        private long? token;
        private bool isDanMap;
        private bool danPauseAlerted;

        [Resolved]
        private IAPIProvider api { get; set; } = null!;

        [Resolved]
        private SessionStatics statics { get; set; } = null!;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        protected SpectatorClient SpectatorClient { get; private set; } = null!;

        [Resolved(canBeNull: true)]
        [CanBeNull]
        private UserStatisticsWatcher userStatisticsWatcher { get; set; }

        [Resolved(canBeNull: true)]
        [CanBeNull]
        private INotificationOverlay notifications { get; set; }

        private readonly Lock scoreSubmissionLock = new Lock();
        private TaskCompletionSource<bool> scoreSubmissionSource;

        protected bool OnlineRecordSendingDisabled =>
            !MosuServerEnvironment.IsThirdPartyServer
            || MosuServerEnvironment.UsesStableProtocol
            || IsPracticeSession
            || UsesSpecialGameplayRateMode;

        protected SubmittingPlayer(PlayerConfiguration configuration = null)
            : base(configuration)
        {
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            if (DrawableRuleset == null)
                return;

            AddInternal(new PlayerTouchInputDetector());
            AddInternal(new GameplayOffsetControl
            {
                Margin = new MarginPadding(20),
                Anchor = Anchor.CentreRight,
                Origin = Anchor.CentreRight,
            });
        }

        protected override void LoadAsyncComplete()
        {
            base.LoadAsyncComplete();

            if (!OnlineRecordSendingDisabled)
                handleTokenRetrieval();
        }

        private bool handleTokenRetrieval()
        {
            var tcs = new TaskCompletionSource<bool>();

            if (Mods.Value.Any(m => !m.UserPlayable || (MosuServerEnvironment.IsThirdPartyServer && m.Type == ModType.Mosu)))
            {
                handleTokenFailure(new InvalidOperationException("Non-user playable mod selected."));
                return false;
            }

            if (!api.IsLoggedIn || api.State.Value == APIState.Failing)
            {
                handleTokenFailure(new InvalidOperationException("Online functionality is not available."), displayNotification: api.State.Value == APIState.Failing);
                return false;
            }

            var req = CreateTokenRequest();

            if (req == null)
            {
                handleTokenFailure(new InvalidOperationException("Request could not be constructed."));
                return false;
            }

            req.Success += r =>
            {
                Logger.Log($"Score submission token retrieved ({r.ID})");
                token = r.ID;
                isDanMap = r.IsDanMap;
                tcs.SetResult(true);
            };
            req.Failure += ex => handleTokenFailure(ex, displayNotification: true);

            api.Queue(req);

            if (!tcs.Task.Wait(30000))
                req.TriggerFailure(new InvalidOperationException("Token retrieval timed out (request never run)"));

            return true;

            void handleTokenFailure(Exception exception, bool displayNotification = false)
            {
                tcs.SetResult(false);

                bool shouldExit = ShouldExitOnTokenRetrievalFailure(exception);

                if (displayNotification || shouldExit)
                {
                    string heading = shouldExit
                        ? "Cannot start play"
                        : "Score will not be submitted";

                    string reason = string.IsNullOrEmpty(exception.Message)
                        ? "Failed to retrieve score submission token."
                        : getUserFacingAPIError(exception);

                    notifications?.Post(new ScoreSubmissionFailureNotification(heading, reason));
                }

                if (shouldExit)
                {
                    Schedule(() =>
                    {
                        ValidForResume = false;
                        this.Exit();
                    });
                }
            }
        }

        protected virtual bool ShouldExitOnTokenRetrievalFailure(Exception exception) => true;

        public override bool AllowCriticalSettingsAdjustment
        {
            get
            {
                if (!IsBreakTime.Value && GameplayClockContainer.CurrentTime - GameplayClockContainer.GameplayStartTime > 10000)
                    return false;

                if (GameplayClockContainer.IsPaused.Value)
                    return false;

                return base.AllowCriticalSettingsAdjustment;
            }
        }

        protected override async Task PrepareScoreForResultsAsync(Score score)
        {
            await base.PrepareScoreForResultsAsync(score).ConfigureAwait(false);
            score.ScoreInfo.Date = DateTimeOffset.Now;

            if (OnlineRecordSendingDisabled)
                return;

            await submitScore(score).ConfigureAwait(false);
            SpectatorClient.EndPlaying(GameplayState);
            userStatisticsWatcher?.RegisterForStatisticsUpdateAfter(score.ScoreInfo);
        }

        protected override void StartGameplay()
        {
            base.StartGameplay();

            realm.WriteAsync(r =>
            {
                var realmBeatmap = r.Find<BeatmapInfo>(Beatmap.Value.BeatmapInfo.ID);
                if (realmBeatmap != null)
                    realmBeatmap.LastPlayed = DateTimeOffset.Now;
            });

            if (!OnlineRecordSendingDisabled && (Ruleset.Value.IsLegacyRuleset() || Ruleset.Value.IsSpecialRuleset()))
                SpectatorClient.BeginPlaying(token, GameplayState, Score);
        }

        public override bool Pause()
        {
            bool wasPaused = GameplayClockContainer.IsPaused.Value;
            bool paused = base.Pause();

            if (!wasPaused && paused)
            {
                Score.ScoreInfo.Pauses.Add((int)Math.Round(GameplayClockContainer.CurrentTime));

                if (isDanMap && !danPauseAlerted)
                {
                    danPauseAlerted = true;
                    notifications?.Post(new SimpleNotification
                    {
                        Text = "You paused: osu!dan doesn't allow pausing, so this play won't be submitted.",
                        Icon = FontAwesome.Solid.Pause,
                    });
                }
            }

            return paused;
        }

        protected override void ConcludeFailedScore(Score score)
        {
            base.ConcludeFailedScore(score);
            submitFromFailOrQuit(score);
        }

        public override bool OnExiting(ScreenExitEvent e)
        {
            bool exiting = base.OnExiting(e);
            submitFromFailOrQuit(Score);
            statics.SetValue(Static.LastLocalUserScore, Score?.ScoreInfo.DeepClone());
            return exiting;
        }

        private void submitFromFailOrQuit(Score score)
        {
            if (OnlineRecordSendingDisabled || score == null)
                return;

            if (LoadedBeatmapSuccessfully)
            {
                var scoreCopy = score.DeepClone();

                Task.Run(async () =>
                {
                    await submitScore(scoreCopy).ConfigureAwait(false);
                    SpectatorClient.EndPlaying(GameplayState);
                }).FireAndForget();
            }
        }

        [CanBeNull]
        protected abstract APIRequest<APIScoreToken> CreateTokenRequest();

        protected abstract APIRequest<MultiplayerScore> CreateSubmissionRequest(Score score, long token);

        private Task submitScore(Score score)
        {
            if (OnlineRecordSendingDisabled)
                return Task.CompletedTask;

            if (Mods.Value.Any(m => !m.UserPlayable || (MosuServerEnvironment.IsThirdPartyServer && m.Type == ModType.Mosu)))
            {
                Logger.Log("Non-submittable mod active, skipping score submission.");
                return Task.CompletedTask;
            }

            var masterClock = GameplayClockContainer as MasterGameplayClockContainer;

            if (masterClock != null && Math.Abs(masterClock.UserPlaybackRate.Value - 1) > 0.001)
            {
                Logger.Log("Score submission cancelled due to user playback rate adjustment.");
                return Task.CompletedTask;
            }

            if (token == null)
            {
                Logger.Log("No token, skipping score submission");
                return Task.CompletedTask;
            }

            if (isDanMap && score.ScoreInfo.Pauses.Count > 0)
            {
                Logger.Log("Paused on an osu!dan map, skipping score submission");
                return Task.CompletedTask;
            }

            if (!score.ScoreInfo.Statistics.Any(s => s.Key.IsHit() && s.Value > 0))
            {
                Logger.Log("No hits registered, skipping score submission");
                return Task.CompletedTask;
            }

            if (score.ScoreInfo.TotalScore == 0)
            {
                Logger.Log("Zero score, skipping score submission");
                return Task.CompletedTask;
            }

            lock (scoreSubmissionLock)
            {
                if (scoreSubmissionSource != null)
                    return scoreSubmissionSource.Task;

                scoreSubmissionSource = new TaskCompletionSource<bool>();
            }

            Logger.Log($"Beginning score submission (token:{token.Value})...");
            var request = CreateSubmissionRequest(score, token.Value);

            request.Success += s =>
            {
                score.ScoreInfo.OnlineID = s.ID;
                score.ScoreInfo.Position = s.Position;

                scoreSubmissionSource.SetResult(true);
                Logger.Log($"Score submission completed! (token:{token.Value} id:{s.ID})");
            };

            request.Failure += e =>
            {
                Logger.Error(e, $"{getUserFacingAPIError(e)}\n\nScore was not submitted (id: {token.Value})");
                scoreSubmissionSource.SetResult(false);
            };

            api.Queue(request);
            return scoreSubmissionSource.Task;
        }

        private static string getUserFacingAPIError(Exception exception)
        {
            switch (exception.Message)
            {
                case @"missing token header":
                case @"invalid client hash":
                case @"invalid verification hash":
                case @"invalid token":
                case @"outdated client":
                    return @"Your client is out of date. Please update your client to submit scores.";

                case @"invalid or missing beatmap_hash":
                    return @"This beatmap does not match the online version.";

                case @"expired token":
                    return @"Score submission token expired.";

                case @"Online functionality is not available.":
                    return @"Online functionality is not available.";

                default:
                    return exception.Message;
            }
        }

        protected override ResultsScreen CreateResults(ScoreInfo score) => new SoloResultsScreen(score)
        {
            AllowRetry = true,
            IsLocalPlay = true,
        };
    }
}
