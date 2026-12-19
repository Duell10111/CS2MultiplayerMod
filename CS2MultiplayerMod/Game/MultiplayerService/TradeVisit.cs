using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Colossal;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Localization;
using Game;
using Game.Assets;
using Game.City;
using Game.SceneFlow;
using Game.Tools;
using Game.UI;
using Game.UI.Menu;
using Unity.Entities;
using UnityEngine;

namespace CS2MultiplayerMod.Game
{
    /// <summary>Where this player is in a trade-region city visit.</summary>
    internal enum TradeVisitState
    {
        None,

        /// <summary>Asked the host; waiting for the visited player's answer.</summary>
        Requesting,

        /// <summary>Accepted; the copy is being saved over there and streamed here.</summary>
        Downloading,

        /// <summary>The copy is here; this player's own city is being saved for the way back.</summary>
        SavingOwn,

        /// <summary>The copy is loading.</summary>
        LoadingVisit,

        /// <summary>Looking around in the copy; tools are locked and nothing is saved.</summary>
        Visiting,

        /// <summary>Loading this player's own city again.</summary>
        Returning,
    }

    /// <summary>
    /// Trade-region city visits on this machine. As visitor: own city saved under a fixed return name, the
    /// received copy staged and loaded, tools locked and autosave paused while looking around, then the
    /// own city loaded again. As visited player: an isolated copy of the open city is saved (like a world
    /// snapshot, so the player's saves stay untouched) and handed to the session to send.
    /// </summary>
    public sealed partial class MultiplayerService
    {
        /// <summary>How long the visited player may take to answer.</summary>
        private const long VisitAnswerTimeoutMs = 30_000;

        /// <summary>How long an accepted visit may wait for the first slice (the other city is saving).</summary>
        private const long VisitFirstChunkTimeoutMs = MultiplayerSession.VisitRouteTimeoutMs + 20_000;

        /// <summary>A load that never starts in this time is given up.</summary>
        private const long VisitLoadStartTimeoutMs = 60_000;

        // Fixed names, never from the network; the trailing underscore keeps one name from prefixing another.
        private const string VisitStagePrefix = "_MP_TradeVisit_";
        private const string VisitReturnPrefix = "_CS2MP_VisitReturn_";

        private TradeVisitState _visitState;
        private long _visitStateSinceMs;
        private int _visitPlayerId;
        private string _visitPlayerName = "";
        private string _visitCityName = "";
        private string _visitError;
        private byte[] _visitCopy;
        private Task _visitSaveTask;
        private bool _visitSawLoading;
        private bool _visitExpectLoad;
        private string _visitReturnName;
        private string _visitStageName;
        private bool _visitCleanupPending;
        private bool _visitAutosaveSuppressed;
        private bool _visitAutosaveWasEnabled;

        // Visited side: the copy being saved for a visitor.
        private long _visitServeId;
        private int _visitServeRequester;
        private Task<BlobSource> _visitServeTask;
        private CancellationTokenSource _visitServeCancel;

        /// <summary>True while this player's own city is not the open world because of a visit (or about to be).</summary>
        internal bool TradeVisitAway => _visitState >= TradeVisitState.SavingOwn;

        /// <summary>The player whose city is being visited, while away; 0 otherwise.</summary>
        internal int TradeVisitAwayPlayerId => TradeVisitAway ? _visitPlayerId : 0;

        /// <summary>
        /// The visit banner's snapshot: <c>{state, player, city, percent, error}</c>; <c>state</c> is "none"
        /// when no visit runs, then <c>error</c> may still hold why the last one failed.
        /// </summary>
        public string TradeVisitJson
        {
            get
            {
                if (_visitState == TradeVisitState.None && string.IsNullOrEmpty(_visitError)) return "";
                int percent = -1;
                if (_visitState == TradeVisitState.Downloading && _session.VisitDownloadTotal > 0)
                    percent = (int)(100L * _session.VisitDownloadReceived / _session.VisitDownloadTotal);
                var sb = new StringBuilder(128);
                sb.Append("{\"state\":\"").Append(_visitState.ToString().ToLowerInvariant()).Append("\",\"player\":");
                SessionFeed.AppendJsonString(sb, _visitPlayerName ?? "");
                sb.Append(",\"city\":");
                SessionFeed.AppendJsonString(sb, _visitCityName ?? "");
                sb.Append(",\"percent\":").Append(percent).Append(",\"error\":");
                SessionFeed.AppendJsonString(sb, _visitError ?? "");
                sb.Append('}');
                return sb.ToString();
            }
        }

        // ---- Visitor ---------------------------------------------------------------------------------------

        /// <summary>UI: visit <paramref name="playerId"/>'s city.</summary>
        public void RequestTradeVisit(int playerId)
        {
            if (_visitState != TradeVisitState.None) return;
            _visitError = null;
            if (!_session.IsTradeRegion || _session.Status != SessionStatus.Connected) return;
            if (!OwnCityOpen())
            {
                _visitError = L10n.T("CS2MP.Visit.Error.NoOwnCity");
                return;
            }
            if (!_session.RequestVisit(playerId)) return;

            TradeCityCard card = FindTradeCity(playerId);
            _visitPlayerId = playerId;
            _visitPlayerName = card != null ? card.PlayerName : "";
            _visitCityName = card != null ? card.CityName : "";
            SetVisitState(TradeVisitState.Requesting);
            _log.Event(LogTopic.Session, "Trade visit: asking to visit player #" + playerId + ".");
        }

        /// <summary>UI: give up on a visit that has not loaded yet.</summary>
        public void CancelTradeVisit()
        {
            if (_visitState != TradeVisitState.Requesting && _visitState != TradeVisitState.Downloading) return;
            _session.CancelVisit();
            _visitCopy = null;
            SetVisitState(TradeVisitState.None);
            _log.Event(LogTopic.Session, "Trade visit canceled before loading.");
        }

        /// <summary>UI: leave the visited city and load this player's own city again.</summary>
        public void ReturnFromTradeVisit()
        {
            if (_visitState != TradeVisitState.Visiting) return;
            SaveGameMetadata own = string.IsNullOrEmpty(_visitReturnName) ? null : JoinMapLoader.FindSave(_visitReturnName);
            if (own == null)
            {
                _visitError = L10n.F("CS2MP.Visit.Error.ReturnMissing", _visitReturnName ?? "?");
                _log.Error(LogTopic.Session, "Trade visit: the return save '" + _visitReturnName + "' is missing.");
                return;
            }

            _visitError = null;
            _visitExpectLoad = true;
            _visitSawLoading = false;
            SetVisitState(TradeVisitState.Returning);
            try
            {
                GameManager.instance.Load(GameMode.Game, Purpose.LoadGame, own);
                _log.Event(LogTopic.Session, "Trade visit: returning to the own city.");
            }
            catch (Exception ex)
            {
                _visitExpectLoad = false;
                SetVisitState(TradeVisitState.Visiting);
                _visitError = L10n.F("CS2MP.Visit.Error.ReturnMissing", _visitReturnName);
                _log.Error(LogTopic.Session, "Trade visit: could not load the own city again: " + ex.Message);
            }
        }

        /// <summary>UI: hide the last visit error.</summary>
        public void DismissTradeVisitError() => _visitError = null;

        private void HandleVisitAnswer(VisitControlMessage answer)
        {
            if ((_visitState != TradeVisitState.Requesting && _visitState != TradeVisitState.Downloading) ||
                answer.PlayerId != _visitPlayerId)
                return;
            if (!string.IsNullOrEmpty(answer.PlayerName)) _visitPlayerName = answer.PlayerName;
            if (answer.Stage == VisitStage.Accepted)
            {
                SetVisitState(TradeVisitState.Downloading);
                _log.Event(LogTopic.Session, "Trade visit accepted by " + _visitPlayerName + "; waiting for the copy.");
                return;
            }
            FailVisit(L10n.T("CS2MP.Visit.Refused." + answer.Reason), "refused (" + answer.Reason + ")");
        }

        private void HandleVisitCopy(int sourcePlayerId, byte[] data)
        {
            if ((_visitState != TradeVisitState.Requesting && _visitState != TradeVisitState.Downloading) ||
                sourcePlayerId != _visitPlayerId)
                return;
            if (!OwnCityOpen())
            {
                FailVisit(L10n.T("CS2MP.Visit.Error.NoOwnCity"), "the own city is no longer open");
                return;
            }

            _visitCopy = data;
            World world = _currentWorld;
            string cityName = "";
            try { cityName = world.GetExistingSystemManaged<CityConfigurationSystem>()?.cityName ?? ""; }
            catch { /* the name only shapes the file name */ }
            _visitReturnName = VisitReturnPrefix + FileToken(cityName) + "_";
            _visitStageName = VisitStagePrefix + _session.LocalPlayerId + "_";
            SetVisitState(TradeVisitState.SavingOwn);
            string returnName = _visitReturnName;
            _visitSaveTask = TaskManager.instance.EnqueueTask(SaveHelpers.kSaveLoadTaskName,
                () => SaveVisitReturn(world, returnName), 1);
            _log.Event(LogTopic.Session, "Trade visit: copy received (" + (data.Length / 1024) +
                " KB); saving the own city as '" + returnName + "' before loading it.");
        }

        /// <summary>Saves the open city under the return name, replacing the previous visit's return save.</summary>
        private async Task SaveVisitReturn(World world, string saveName)
        {
            MenuUISystem menu = world != null ? world.GetExistingSystemManaged<MenuUISystem>() : null;
            GameManager manager = GameManager.instance;
            if (menu == null || manager == null)
                throw new InvalidOperationException("The active game save systems are unavailable.");

            JoinMapLoader.DeleteStaged(_log, saveName);
            SaveInfo saveInfo = menu.GetSaveInfo(autoSave: false);
            RenderTexture preview = null;
            try
            {
                try
                {
                    Camera camera = Camera.main;
                    if (camera != null)
                    {
                        preview = ScreenCaptureHelper.CreateRenderTarget("CS2MP-VisitReturn", 680, 383);
                        ScreenCaptureHelper.CaptureScreenshot(camera, preview, new MenuHelpers.SaveGamePreviewSettings());
                    }
                }
                catch (Exception ex)
                {
                    if (preview != null) { UnityEngine.Object.Destroy(preview); preview = null; }
                    _log.Warn(LogTopic.Session, "Trade visit: no preview for the return save: " + ex.Message);
                }

                bool completed = preview != null
                    ? await manager.Save(saveName, saveInfo, AssetDatabase.user, preview)
                    : await manager.Save(saveName, saveInfo, AssetDatabase.user, (ScreenCaptureHelper.AsyncRequest)null);
                if (!completed || JoinMapLoader.FindSave(saveName) == null)
                    throw new InvalidOperationException("The game did not create the return save.");
            }
            finally
            {
                if (preview != null) UnityEngine.Object.Destroy(preview);
            }
        }

        private void StartVisitLoad()
        {
            byte[] copy = _visitCopy;
            _visitCopy = null;
            if (copy == null)
            {
                FailVisit(L10n.T("CS2MP.Visit.Error.LoadFailed"), "no copy to load");
                return;
            }

            PauseAutosaveForVisit();
            _visitExpectLoad = true;
            _visitSawLoading = false;
            SetVisitState(TradeVisitState.LoadingVisit);
            if (!JoinMapLoader.StageAndLoad(copy, _log, _visitStageName, claimLoad: false))
            {
                _visitExpectLoad = false;
                RestoreAutosaveAfterVisit();
                _visitCleanupPending = true;
                FailVisit(L10n.T("CS2MP.Visit.Error.LoadFailed"), "the copy could not be loaded");
            }
        }

        // ---- Visited player --------------------------------------------------------------------------------

        private void HandleVisitRequest(long transferId, int requesterId, string requesterName)
        {
            if (!_session.IsTradeRegion) return;
            VisitRefusal refusal = VisitRefusal.None;
            if (Mod.Setting != null && !Mod.Setting.TradeAllowVisits) refusal = VisitRefusal.NotAllowed;
            else if (TradeVisitAway || !OwnCityOpen()) refusal = VisitRefusal.NoCity;
            else if (_visitServeTask != null || _session.VisitUploadActive) refusal = VisitRefusal.Busy;
            if (refusal != VisitRefusal.None)
            {
                _session.RefuseVisit(transferId, refusal);
                _log.Event(LogTopic.Session, "Trade visit from " + requesterName + " refused (" + refusal + ").");
                return;
            }

            _session.AcceptVisit(transferId);
            AppendSessionActivity(L10n.F("CS2MP.Visit.Incoming", string.IsNullOrEmpty(requesterName) ? "?" : requesterName));
            _visitServeId = transferId;
            _visitServeRequester = requesterId;
            _visitServeCancel = new CancellationTokenSource();
            World world = _currentWorld;
            _visitServeTask = CreateVisitSnapshot(world, _visitServeCancel.Token);
            _log.Event(LogTopic.Session, "Trade visit " + transferId + ": " + requesterName +
                " visits this city; saving a copy.");
        }

        private void HandleVisitCanceled(long transferId)
        {
            if (transferId != _visitServeId || _visitServeCancel == null) return;
            _visitServeCancel.Cancel();
            _log.Event(LogTopic.Session, "Trade visit " + transferId + " canceled by the visitor.");
        }

        /// <summary>An isolated copy of the open city, in the save queue like a world snapshot.</summary>
        private async Task<BlobSource> CreateVisitSnapshot(World world, CancellationToken cancellation)
        {
            void Validate()
            {
                cancellation.ThrowIfCancellationRequested();
                if (world == null || !world.IsCreated || !ReferenceEquals(world, _currentWorld) ||
                    !_session.IsTradeRegion || _session.Status != SessionStatus.Connected || TradeVisitAway)
                    throw new OperationCanceledException("The city to copy is no longer open.");
            }

            await SnapshotSaveGate.WaitAsync(cancellation);
            BlobSource snapshot = null;
            try
            {
                await TaskManager.instance.EnqueueTask(SaveHelpers.kSaveLoadTaskName,
                    async () => { snapshot = await SaveIsolatedSnapshot(world, Validate, cancellation); }, 1);
                Validate();
                if (snapshot == null || snapshot.Length == 0)
                    throw new InvalidOperationException("The game produced no city copy.");
                return snapshot;
            }
            catch { snapshot?.Dispose(); throw; }
            finally { SnapshotSaveGate.Release(); }
        }

        private void PumpVisitServe()
        {
            Task<BlobSource> task = _visitServeTask;
            if (task == null || !task.IsCompleted) return;

            long id = _visitServeId;
            bool canceled = _visitServeCancel != null && _visitServeCancel.IsCancellationRequested;
            _visitServeTask = null;
            _visitServeCancel?.Dispose();
            _visitServeCancel = null;
            _visitServeId = 0;

            if (task.Status == TaskStatus.RanToCompletion)
            {
                using (BlobSource copy = task.Result)
                {
                    if (canceled) return;
                    if (!_session.StartVisitUpload(id, _visitServeRequester, copy))
                    {
                        _session.RefuseVisit(id, VisitRefusal.Failed);
                        _log.Warn(LogTopic.Session, "Trade visit " + id + ": the copy could not be sent.");
                    }
                }
                return;
            }

            if (canceled) return;
            Exception failure = task.Exception?.GetBaseException();
            _session.RefuseVisit(id, VisitRefusal.Failed);
            _log.Warn(LogTopic.Session, "Trade visit " + id + ": saving the copy failed" +
                (failure != null ? ": " + failure.Message : "."));
        }

        // ---- Shared ----------------------------------------------------------------------------------------

        /// <summary>Per frame from <see cref="Update"/>.</summary>
        private void PumpTradeVisit()
        {
            PumpVisitServe();
            GameManager manager = GameManager.instance;
            if (manager == null) return;
            long age = NowMs - _visitStateSinceMs;

            switch (_visitState)
            {
                case TradeVisitState.Requesting:
                    if (age > VisitAnswerTimeoutMs || _session.Status != SessionStatus.Connected)
                    {
                        _session.CancelVisit();
                        FailVisit(L10n.T("CS2MP.Visit.Error.NoAnswer"), "no answer");
                    }
                    break;

                case TradeVisitState.Downloading:
                    if (_session.Status != SessionStatus.Connected ||
                        (age > VisitFirstChunkTimeoutMs && _session.VisitDownloadReceived == 0))
                    {
                        _session.CancelVisit();
                        FailVisit(L10n.T("CS2MP.Visit.Error.NoAnswer"), "the copy never arrived");
                    }
                    break;

                case TradeVisitState.SavingOwn:
                    if (_visitSaveTask == null || !_visitSaveTask.IsCompleted) break;
                    Task save = _visitSaveTask;
                    _visitSaveTask = null;
                    if (save.Status != TaskStatus.RanToCompletion)
                    {
                        _visitCopy = null;
                        FailVisit(L10n.T("CS2MP.Visit.Error.SaveFailed"), "saving the own city failed: " +
                            (save.Exception?.GetBaseException().Message ?? "canceled"));
                        break;
                    }
                    StartVisitLoad();
                    break;

                case TradeVisitState.LoadingVisit:
                    if (manager.isGameLoading) { _visitSawLoading = true; break; }
                    if (_visitSawLoading)
                    {
                        SetVisitState(TradeVisitState.Visiting);
                        AppendSessionActivity(L10n.F("CS2MP.Visit.Started", VisitTitle()));
                        _log.Event(LogTopic.Session, "Trade visit: now looking around in " + VisitTitle() + ".");
                    }
                    else if (age > VisitLoadStartTimeoutMs)
                    {
                        _visitExpectLoad = false;
                        RestoreAutosaveAfterVisit();
                        _visitCleanupPending = true;
                        FailVisit(L10n.T("CS2MP.Visit.Error.LoadFailed"), "the copy never started loading");
                    }
                    break;

                case TradeVisitState.Visiting:
                    LockToolsForVisit();
                    break;

                case TradeVisitState.Returning:
                    if (manager.isGameLoading) { _visitSawLoading = true; break; }
                    if (_visitSawLoading)
                    {
                        RestoreAutosaveAfterVisit();
                        _visitCleanupPending = true;
                        SetVisitState(TradeVisitState.None);
                        AppendSessionActivity(L10n.T("CS2MP.Visit.Back"));
                        _log.Event(LogTopic.Session, "Trade visit over: back in the own city.");
                    }
                    else if (age > VisitLoadStartTimeoutMs)
                    {
                        _visitExpectLoad = false;
                        SetVisitState(TradeVisitState.Visiting);
                        _visitError = L10n.F("CS2MP.Visit.Error.ReturnMissing", _visitReturnName ?? "?");
                        _log.Error(LogTopic.Session, "Trade visit: the own city never started loading.");
                    }
                    break;
            }

            if (_visitCleanupPending && !manager.isGameLoading && _visitState == TradeVisitState.None &&
                !string.IsNullOrEmpty(_visitStageName))
            {
                _visitCleanupPending = false;
                JoinMapLoader.DeleteStaged(_log, _visitStageName);
            }
        }

        /// <summary>
        /// From <see cref="HandleWorldTransition"/>: our own loads pass; any other load or the main menu while
        /// away ends the visit (the player left the copy on their own).
        /// </summary>
        private void NoteTradeVisitTransition(GameMode mode)
        {
            if (_visitExpectLoad)
            {
                _visitExpectLoad = false;
                return;
            }
            if (!TradeVisitAway) return;
            _log.Event(LogTopic.Session, "Trade visit ended: another world was opened (" + mode + ").");
            // The own city was saved before leaving it; say where, in case it is not what opens now.
            if (_visitState != TradeVisitState.SavingOwn && !string.IsNullOrEmpty(_visitReturnName))
                _visitError = L10n.F("CS2MP.Visit.Error.Ended", _visitReturnName);
            _visitSaveTask = null;
            _visitCopy = null;
            RestoreAutosaveAfterVisit();
            _visitCleanupPending = true;
            SetVisitState(TradeVisitState.None);
        }

        /// <summary>Process teardown: drop the visit copy and give autosave back.</summary>
        private void ShutdownTradeVisit()
        {
            _visitServeCancel?.Cancel();
            RestoreAutosaveAfterVisit();
            if (!string.IsNullOrEmpty(_visitStageName)) JoinMapLoader.DeleteStaged(_log, _visitStageName);
            _visitState = TradeVisitState.None;
        }

        private void FailVisit(string message, string logReason)
        {
            _visitError = message;
            SetVisitState(TradeVisitState.None);
            _log.Warn(LogTopic.Session, "Trade visit failed: " + logReason + ".");
        }

        private void SetVisitState(TradeVisitState state)
        {
            _visitState = state;
            _visitStateSinceMs = NowMs;
        }

        /// <summary>A city of this player's own is open and settled (not loading, not saving a copy for the player).</summary>
        private bool OwnCityOpen()
        {
            if (TradeVisitAway || _currentWorld == null || ClientWorldSaveInProgress) return false;
            try
            {
                GameManager manager = GameManager.instance;
                return manager != null && manager.gameMode.IsGame() && !manager.isGameLoading;
            }
            catch { return false; }
        }

        private string VisitTitle() =>
            !string.IsNullOrEmpty(_visitCityName)
                ? _visitCityName + (string.IsNullOrEmpty(_visitPlayerName) ? "" : " (" + _visitPlayerName + ")")
                : _visitPlayerName ?? "?";

        /// <summary>Only the default tool while visiting: nothing can be built in the copy.</summary>
        private void LockToolsForVisit()
        {
            if (_currentWorld == null) return;
            try
            {
                ToolSystem tools = _currentWorld.GetOrCreateSystemManaged<ToolSystem>();
                DefaultToolSystem defaultTool = _currentWorld.GetOrCreateSystemManaged<DefaultToolSystem>();
                if (tools != null && defaultTool != null && tools.activeTool != defaultTool)
                    tools.activeTool = defaultTool;
            }
            catch
            {
                // Expected for a frame at a world boundary.
            }
        }

        private void PauseAutosaveForVisit()
        {
            if (_visitAutosaveSuppressed) return;
            try
            {
                var general = GameManager.instance.settings.general;
                _visitAutosaveWasEnabled = general.autoSave;
                if (_visitAutosaveWasEnabled) general.autoSave = false;
                _visitAutosaveSuppressed = true;
            }
            catch (Exception ex)
            {
                _log.Warn(LogTopic.Session, "Trade visit: could not pause autosave: " + ex.Message);
            }
        }

        private void RestoreAutosaveAfterVisit()
        {
            if (!_visitAutosaveSuppressed) return;
            _visitAutosaveSuppressed = false;
            if (!_visitAutosaveWasEnabled) return;
            try { GameManager.instance.settings.general.autoSave = true; }
            catch (Exception ex)
            {
                _log.Warn(LogTopic.Session,
                    "Trade visit: could not restore autosave - re-enable it in the game options: " + ex.Message);
            }
        }

        /// <summary>Letters and digits only, so the save name is a safe, predictable file name.</summary>
        private static string FileToken(string text)
        {
            var sb = new StringBuilder();
            foreach (char c in text ?? "")
            {
                if (sb.Length >= 32) break;
                if (c < 128 && char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "City";
        }
    }
}
