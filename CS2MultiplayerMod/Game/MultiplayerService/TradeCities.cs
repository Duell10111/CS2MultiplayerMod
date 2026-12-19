using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Game
{
    /// <summary>One player's city as the trade view shows it, from their latest <see cref="CityInfoMessage"/>.</summary>
    internal sealed class TradeCityCard
    {
        public int PlayerId;
        public string PlayerName = "";
        public bool InCity;
        public string CityName = "";
        public int Population;
        public long Money;
        public int Milestone;
        public int Happiness;
        public bool AcceptsVisits;
        public int VisitingPlayerId;
        public int PreviewVersion;

        /// <summary>The preview's file name in the preview folder; null until one arrived.</summary>
        public string PreviewFile;
    }

    /// <summary>
    /// Trade-region city cards on this machine. Previews are written as JPEG files to a temporary folder that
    /// the UI reads through its own host name (<see cref="PreviewHost"/>); the file name carries the player
    /// id and preview version, so a new image is never served from the UI's cache.
    /// </summary>
    public sealed partial class MultiplayerService
    {
        private const string PreviewHost = "cs2mp-cities";

        private readonly Dictionary<int, TradeCityCard> _tradeCities = new Dictionary<int, TradeCityCard>();
        private string _tradeCitiesJson = "";
        private bool _tradeCitiesDirty;
        private string _previewFolder;
        private bool _previewHostRegistered;

        /// <summary>
        /// The city cards for the trade view, own city included: <c>[{id, player, city, local, inCity,
        /// population, money, milestone, happiness, acceptsVisits, visiting, preview}]</c>; empty outside a
        /// trade region.
        /// </summary>
        public string TradeCitiesJson
        {
            get
            {
                if (_tradeCitiesDirty)
                {
                    _tradeCitiesDirty = false;
                    _tradeCitiesJson = BuildTradeCitiesJson();
                }
                return _tradeCitiesJson;
            }
        }

        internal TradeCityCard FindTradeCity(int playerId) =>
            _tradeCities.TryGetValue(playerId, out TradeCityCard card) ? card : null;

        private void RecordCityInfo(CityInfoMessage info)
        {
            if (!info.Present)
            {
                if (_tradeCities.TryGetValue(info.PlayerId, out TradeCityCard gone))
                {
                    DeletePreview(gone.PreviewFile);
                    _tradeCities.Remove(info.PlayerId);
                    _tradeCitiesDirty = true;
                }
                return;
            }

            if (!_tradeCities.TryGetValue(info.PlayerId, out TradeCityCard card))
            {
                card = new TradeCityCard { PlayerId = info.PlayerId };
                _tradeCities[info.PlayerId] = card;
            }
            else
                TickerFromCard(card, info);
            card.PlayerName = info.PlayerName ?? "";
            card.InCity = info.InCity;
            card.CityName = info.CityName ?? "";
            card.Population = info.Population;
            card.Money = info.Money;
            card.Milestone = info.Milestone;
            card.Happiness = info.Happiness;
            card.AcceptsVisits = info.AcceptsVisits;
            card.VisitingPlayerId = info.VisitingPlayerId;
            if (info.Preview != null && info.Preview.Length > 0 &&
                (info.PreviewVersion != card.PreviewVersion || card.PreviewFile == null))
            {
                string file = WritePreview(info.PlayerId, info.PreviewVersion, info.Preview);
                if (file != null)
                {
                    DeletePreview(card.PreviewFile);
                    card.PreviewFile = file;
                }
            }
            card.PreviewVersion = info.PreviewVersion;
            _tradeCitiesDirty = true;
        }

        /// <summary>A new or ended session: no cards, no preview files.</summary>
        private void ClearTradeCities()
        {
            foreach (TradeCityCard card in _tradeCities.Values) DeletePreview(card.PreviewFile);
            _tradeCities.Clear();
            _tradeCitiesDirty = true;
            ClearTicker();
        }

        /// <summary>The file name, or null when the image could not be written (the card then shows none).</summary>
        private string WritePreview(int playerId, int version, byte[] jpeg)
        {
            try
            {
                string folder = PreviewFolder();
                if (folder == null) return null;
                // Both parts are numbers: nothing from the network names a file.
                string file = playerId + "-" + version + ".jpg";
                File.WriteAllBytes(Path.Combine(folder, file), jpeg);
                return file;
            }
            catch (Exception ex)
            {
                _log.Warn(LogTopic.Session, "Could not store a city preview: " + ex.Message);
                return null;
            }
        }

        private void DeletePreview(string file)
        {
            if (string.IsNullOrEmpty(file) || _previewFolder == null) return;
            try { File.Delete(Path.Combine(_previewFolder, file)); }
            catch { /* a stale image in the temp folder is harmless */ }
        }

        /// <summary>The preview folder, emptied and registered with the UI on first use.</summary>
        private string PreviewFolder()
        {
            if (_previewFolder == null)
            {
                string folder = Path.Combine(Path.GetTempPath(), "CS2MP-Cities");
                try
                {
                    if (Directory.Exists(folder))
                        foreach (string old in Directory.GetFiles(folder, "*.jpg")) File.Delete(old);
                }
                catch { /* leftovers from an earlier run are only clutter */ }
                Directory.CreateDirectory(folder);
                _previewFolder = folder;
            }

            if (!_previewHostRegistered)
            {
                try
                {
                    Colossal.UI.UIManager.defaultUISystem.AddHostLocation(PreviewHost, _previewFolder, false, 0);
                    _previewHostRegistered = true;
                }
                catch (Exception ex)
                {
                    _log.Warn(LogTopic.Session, "City previews unavailable: the UI host could not be added (" +
                        ex.Message + ").");
                    return null;
                }
            }
            return _previewFolder;
        }

        private string BuildTradeCitiesJson()
        {
            if (_tradeCities.Count == 0) return "";
            var cards = new List<TradeCityCard>(_tradeCities.Values);
            int local = _session.LocalPlayerId;
            // Own city first, then the others by player id (join order).
            cards.Sort((a, b) => a.PlayerId == local ? -1 : b.PlayerId == local ? 1 : a.PlayerId.CompareTo(b.PlayerId));

            var sb = new StringBuilder(256 * cards.Count);
            sb.Append('[');
            for (int i = 0; i < cards.Count; i++)
            {
                TradeCityCard c = cards[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(c.PlayerId).Append(",\"player\":");
                SessionFeed.AppendJsonString(sb, c.PlayerName);
                sb.Append(",\"city\":");
                SessionFeed.AppendJsonString(sb, c.CityName);
                sb.Append(",\"local\":").Append(c.PlayerId == local ? "true" : "false")
                  .Append(",\"inCity\":").Append(c.InCity ? "true" : "false")
                  .Append(",\"population\":").Append(c.Population)
                  .Append(",\"money\":").Append(c.Money)
                  .Append(",\"milestone\":").Append(c.Milestone)
                  .Append(",\"happiness\":").Append(c.Happiness)
                  .Append(",\"acceptsVisits\":").Append(c.AcceptsVisits ? "true" : "false")
                  .Append(",\"visiting\":");
                TradeCityCard visited = c.VisitingPlayerId > 0 ? FindTradeCity(c.VisitingPlayerId) : null;
                SessionFeed.AppendJsonString(sb, visited != null
                    ? (string.IsNullOrEmpty(visited.CityName) ? visited.PlayerName : visited.CityName)
                    : "");
                sb.Append(",\"preview\":");
                SessionFeed.AppendJsonString(sb, c.PreviewFile != null ? "coui://" + PreviewHost + "/" + c.PreviewFile : "");
                sb.Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }
    }
}
