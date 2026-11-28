using System;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Control;

namespace SyncBeat {
    public struct MediaSessionState {
        public bool Valid;
        public bool IsPlaying;
        public double PositionSec;
        public double DurationSec;
        public string Title;
        public string Artist;
        public DateTimeOffset LastUpdatedUtc;
    }

    // Lightweight Windows 11 SMTC reader: reads exact QQ Music real playback position (handles seeks, pause/resume, track changes!)
    public class MediaSessionTracker {
        GlobalSystemMediaTransportControlsSessionManager manager;
        bool initAttempted = false;
        string lastCachedTitle = "";
        string lastCachedArtist = "";
        GlobalSystemMediaTransportControlsSession lastMetaSession = null;
        DateTime lastMetaFetchUtc = DateTime.MinValue;

        static Task<T> AwaitWinRt<T>(IAsyncOperation<T> op) {
            var tcs = new TaskCompletionSource<T>();
            op.Completed = (info, status) => {
                if (status == AsyncStatus.Completed) {
                    try { tcs.TrySetResult(info.GetResults()); } catch (Exception ex) { tcs.TrySetException(ex); }
                } else if (status == AsyncStatus.Canceled) {
                    tcs.TrySetCanceled();
                } else {
                    tcs.TrySetException(info.ErrorCode ?? new Exception("WinRT async failed"));
                }
            };
            return tcs.Task;
        }

        public async Task<MediaSessionState> PollAsync() {
            var state = new MediaSessionState();
            try {
                if (manager == null) {
                    if (initAttempted) return state;
                    initAttempted = true;
                    manager = await AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (manager == null) return state;
                }

                GlobalSystemMediaTransportControlsSession target = null;
                var sessions = manager.GetSessions();
                if (sessions != null) {
                    for (int i = 0; i < sessions.Count; i++) {
                        var s = sessions[i];
                        string appId = s.SourceAppUserModelId ?? "";
                        if (appId.IndexOf("QQMusic", StringComparison.OrdinalIgnoreCase) >= 0) {
                            target = s;
                            break;
                        }
                    }
                }
                if (target == null) return state;

                var pb = target.GetPlaybackInfo();
                bool playing = (pb != null && pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
                var tl = target.GetTimelineProperties();
                if (tl == null) return state;

                double endSec = tl.EndTime.TotalSeconds;
                double rawPos = tl.Position.TotalSeconds;
                DateTimeOffset updated = tl.LastUpdatedTime;
                double realPos = rawPos;
                if (playing && updated > DateTimeOffset.MinValue) {
                    double elapsed = (DateTimeOffset.UtcNow - updated).TotalSeconds;
                    if (elapsed >= 0.0 && elapsed < 600.0) realPos += elapsed;
                }
                if (endSec > 1.0 && realPos > endSec) realPos = endSec;
                if (realPos < 0.0) realPos = 0.0;

                // Refresh Title/Artist metadata at most every 800ms (or on session change)
                if (target != lastMetaSession || (DateTime.UtcNow - lastMetaFetchUtc).TotalMilliseconds >= 800) {
                    lastMetaSession = target;
                    lastMetaFetchUtc = DateTime.UtcNow;
                    try {
                        var props = await AwaitWinRt(target.TryGetMediaPropertiesAsync());
                        if (props != null) {
                            lastCachedTitle = (props.Title ?? "").Trim();
                            lastCachedArtist = (props.Artist ?? "").Trim();
                        }
                    } catch {}
                }

                state.Valid = (endSec > 1.0 || rawPos > 0.0 || !string.IsNullOrEmpty(lastCachedTitle));
                state.IsPlaying = playing;
                state.PositionSec = realPos;
                state.DurationSec = endSec;
                state.Title = lastCachedTitle;
                state.Artist = lastCachedArtist;
                state.LastUpdatedUtc = updated;
            } catch {
                // Reset manager on WinRT RPC hiccup so next poll recovers cleanly
                manager = null;
                initAttempted = false;
            }
            return state;
        }
    }
}
