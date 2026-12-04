using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MissionPlanner.AeroAid.Branding;
using MissionPlanner.AeroAid.Bridge;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.AeroAid.UI;

namespace MissionPlanner.AeroAid.Views
{
    /// <summary>
    /// Cloud delivery requests from the AeroAid app: pairing, link status, readiness, and the operator workflow
    /// (Authorise -> Launch, Reject, Abort). Every flight action is confirmed here and uses the normal
    /// flight-controller checks.
    /// </summary>
    public class DeliveryRequestsView : AeroScreen
    {
        private static CloudBridge Bridge => CloudBridge.Instance;
        private static DeliveryRequestManager Mgr => CloudBridge.Instance.Manager;

        private readonly StatusTile link = new StatusTile { Caption = "Cloud link" };
        private readonly StatusTile station = new StatusTile { Caption = "Station", ShowDot = false };
        private readonly StatusTile accepting = new StatusTile { Caption = "New requests" };
        private readonly StatusTile ready = new StatusTile { Caption = "Aircraft" };
        private readonly StatusTile active = new StatusTile { Caption = "Active delivery" };

        private readonly Label banner;
        private readonly Panel pairPanel;
        private readonly TextBox serverBox;
        private readonly TextBox nameBox;
        private readonly Label codeLabel;
        private readonly ListView list;
        private readonly Label details;
        private readonly AeroButton connectBtn, acceptBtn, pairBtn, authorizeBtn, launchBtn, rejectBtn, abortBtn;
        private readonly NumericUpDown cruise, drop, hover;
        private readonly Timer refresh = new Timer { Interval = 1000 };
        private bool busy;
        private bool rendering;

        public DeliveryRequestsView() : base("Delivery Requests",
            "Medical delivery requests from the AeroAid app - review, authorise and launch through the normal flight checks")
        {
            var p = BrandingManager.Palette;
            connectBtn = AeroDraw.Button("Connect", AeroIcons.Link, AeroButtonStyle.Primary, 150);
            connectBtn.Click += (s, e) => ToggleConnection();
            acceptBtn = AeroDraw.Button("Pause requests", AeroIcons.Lock, AeroButtonStyle.Secondary, 170);
            acceptBtn.Click += (s, e) => Bridge.SetAccepting(!Mgr.Accepting);
            pairBtn = AeroDraw.Button("Pair / server", AeroIcons.Plug, AeroButtonStyle.Secondary, 150);
            pairBtn.Click += (s, e) =>
            {
                pairPanel.Visible = !pairPanel.Visible;
                UpdateUi();
            };
            HeaderTools.Controls.Add(connectBtn);
            HeaderTools.Controls.Add(acceptBtn);
            HeaderTools.Controls.Add(pairBtn);

            banner = new Label
            {
                Dock = DockStyle.Top, Height = 0, ForeColor = p.Text, BackColor = Color.FromArgb(0x4A, 0x1E, 0x1C),
                Font = AeroDraw.UiFont(10f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 0, 0)
            };

            // ---- pairing
            serverBox = AeroDraw.TextBox(BridgeSettings.ServerUrl);
            serverBox.Width = 360;
            nameBox = AeroDraw.TextBox(BridgeSettings.StationName);
            nameBox.Width = 360;
            var startPair = AeroDraw.Button("Get pairing code", AeroIcons.Link, AeroButtonStyle.Primary, 190);
            startPair.Click += (s, e) => StartPairing();
            var unpair = AeroDraw.Button("Unpair", AeroIcons.Stop, AeroButtonStyle.Secondary, 120);
            unpair.Click += (s, e) => Unpair();
            codeLabel = new Label
            {
                AutoSize = true, ForeColor = p.Accent, Font = AeroDraw.UiFont(26f, FontStyle.Bold),
                Margin = new Padding(0, 4, 0, 4)
            };
            var grid = AeroDraw.FormGrid();
            AeroDraw.AddRow(grid, "AeroAid server URL", serverBox, "https://... (Railway) or http://localhost:8080");
            AeroDraw.AddRow(grid, "Station name", nameBox, "shown to app users");
            var btns = new FlowLayoutPanel { AutoSize = true, BackColor = Color.Transparent };
            btns.Controls.Add(startPair);
            btns.Controls.Add(unpair);
            AeroDraw.AddRow(grid, "", btns);
            AeroDraw.AddRow(grid, "Pairing code", codeLabel);
            pairPanel = Card("Pair with the AeroAid cloud", AeroIcons.Link, grid, 250);

            // ---- requests
            list = new ListView
            {
                Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable, BackColor = p.Surface, ForeColor = p.Text,
                BorderStyle = BorderStyle.None, Font = AeroDraw.UiFont(9.5f)
            };
            list.Columns.Add("Received", 80);
            list.Columns.Add("Requested by", 160);
            list.Columns.Add("Payload", 160);
            list.Columns.Add("Distance", 90);
            list.Columns.Add("Status", 230);
            list.Columns.Add("Expires in", 90);
            list.SelectedIndexChanged += (s, e) => { if (!rendering) UpdateUi(); };

            authorizeBtn = AeroDraw.Button("Authorise", AeroIcons.Check, AeroButtonStyle.Primary, 150);
            authorizeBtn.Click += async (s, e) => await Run(id => Mgr.AuthorizeAsync(id));
            launchBtn = AeroDraw.Button("Launch", AeroIcons.Takeoff, AeroButtonStyle.Primary, 150);
            launchBtn.Click += async (s, e) => await Run(id => Mgr.LaunchAsync(id));
            rejectBtn = AeroDraw.Button("Reject", AeroIcons.Stop, AeroButtonStyle.Secondary, 130);
            rejectBtn.Click += async (s, e) => await Run(id =>
                FlightActionsConfirm("Reject request", "Reject this delivery request? The requester is notified.")
                    ? Mgr.RejectAsync(id, null)
                    : Task.FromResult("cancelled"));
            abortBtn = AeroDraw.Button("Abort / RTL", AeroIcons.Home, AeroButtonStyle.Secondary, 150);
            abortBtn.Click += async (s, e) => await Run(id => Mgr.AbortAsync(id));

            details = new Label
            {
                Dock = DockStyle.Fill, ForeColor = p.Text, Font = AeroDraw.UiFont(9.5f), Padding = new Padding(4, 6, 4, 0)
            };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, BackColor = p.Surface };
            actions.Controls.AddRange(new Control[] { authorizeBtn, launchBtn, rejectBtn, abortBtn });
            var detailPanel = new Panel { Dock = DockStyle.Bottom, Height = 150, BackColor = p.Surface };
            detailPanel.Controls.Add(details);
            detailPanel.Controls.Add(actions);
            var reqInner = new Panel { Dock = DockStyle.Fill, BackColor = p.Surface };
            reqInner.Controls.Add(list);
            reqInner.Controls.Add(detailPanel);
            var requestsCard = Card("Requests", AeroIcons.Mission, reqInner, 430);

            // ---- mission profile
            var maxCruise = (decimal)Math.Max(10, Math.Min(120, AeroSettings.MaxAltitude));
            cruise = AeroDraw.Number(Clamp((decimal)BridgeSettings.CruiseAltitude, 10, maxCruise), 10, maxCruise, 0, 5);
            drop = AeroDraw.Number(Clamp((decimal)BridgeSettings.DropAltitude, 3, 60), 3, 60, 0, 1);
            hover = AeroDraw.Number(Clamp(BridgeSettings.HoverSeconds, 5, 120), 5, 120, 0, 5);
            var save = AeroDraw.Button("Save profile", AeroIcons.Save, AeroButtonStyle.Secondary, 150);
            save.Click += (s, e) => SaveProfile();
            var prof = AeroDraw.FormGrid();
            AeroDraw.AddRow(prof, "Cruise altitude (m)", cruise, "limited by Settings > max altitude");
            AeroDraw.AddRow(prof, "Drop altitude (m)", drop, "hover height over the requester");
            AeroDraw.AddRow(prof, "Hover time (s)", hover, "time for the hand-over");
            AeroDraw.AddRow(prof, "", save);
            var profileCard = Card("Delivery mission profile", AeroIcons.Takeoff, prof, 230);

            // bottom-most first (DockStyle.Top stacks the last added on top)
            Body.Controls.Add(profileCard);
            Body.Controls.Add(requestsCard);
            Body.Controls.Add(pairPanel);
            Body.Controls.Add(TileRow(link, station, accepting, ready, active));
            Body.Controls.Add(banner);

            pairPanel.Visible = !BridgeSettings.IsPaired;
            refresh.Tick += (s, e) => UpdateUi();
        }

        private static decimal Clamp(decimal v, decimal min, decimal max) => Math.Max(min, Math.Min(max, v));

        private static bool FlightActionsConfirm(string title, string text) => Flight.FlightActions.Confirm(title, text);

        private Panel Card(string title, string glyph, Control content, int height)
        {
            var card = new AeroCard { Title = title, Glyph = glyph, Dock = DockStyle.Fill };
            content.Dock = DockStyle.Fill;
            card.Controls.Add(content);
            var wrap = new Panel
            {
                Dock = DockStyle.Top, Height = height, BackColor = BrandingManager.Palette.Background,
                Padding = new Padding(0, 0, 0, 8)
            };
            wrap.Controls.Add(card);
            return wrap;
        }

        private Control TileRow(params StatusTile[] tiles)
        {
            var flow = new FlowLayoutPanel { BackColor = BrandingManager.Palette.Surface };
            foreach (var t in tiles)
            {
                t.Size = new Size(200, 60);
                t.BackColor = BrandingManager.Palette.SurfaceAlt;
                flow.Controls.Add(t);
            }

            return Card("AeroAid cloud", AeroIcons.Link, flow, 132);
        }

        protected override void OnScreenActivated()
        {
            Bridge.StateChanged += OnBridgeChanged;
            Mgr.Changed += OnBridgeChanged;
            refresh.Start();
            UpdateUi();
        }

        protected override void OnScreenDeactivated()
        {
            Bridge.StateChanged -= OnBridgeChanged;
            Mgr.Changed -= OnBridgeChanged;
            refresh.Stop();
        }

        private void OnBridgeChanged() => AeroDraw.SafeInvoke(this, UpdateUi);

        // ------------------------------------------------------------------ actions

        private void ToggleConnection()
        {
            var flying = Mgr.Active != null && Mgr.Active.IsFlying;
            if (Bridge.State == BridgeState.Online || Bridge.State == BridgeState.Connecting || Bridge.State == BridgeState.Offline)
            {
                if (flying && !FlightActionsConfirm("Disconnect cloud link",
                        "A delivery is in progress. Disconnecting stops progress reports to the requester (the drone keeps flying its mission). Disconnect?"))
                    return;
                Bridge.Disable();
            }
            else
            {
                if (!BridgeSettings.IsPaired)
                {
                    pairPanel.Visible = true;
                    CustomMessageBox.Show("Pair this ground station first: enter the server URL and get a pairing code.", BrandingManager.AppName);
                    return;
                }

                Bridge.Connect();
            }

            UpdateUi();
        }

        private void StartPairing()
        {
            var url = serverBox.Text.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https"))
            {
                CustomMessageBox.Show("Enter the server URL, e.g. https://aeroaid-backend.up.railway.app", BrandingManager.AppName);
                return;
            }

            if (u.Scheme == "http" && !u.IsLoopback &&
                !FlightActionsConfirm("Unencrypted connection",
                    "This server URL is not HTTPS. The station secret and telemetry would be sent unencrypted. Continue?"))
                return;
            var name = string.IsNullOrWhiteSpace(nameBox.Text) ? "AeroAid Ground Station" : nameBox.Text.Trim();
            Bridge.BeginPairing(url, name.Length > 60 ? name.Substring(0, 60) : name);
            UpdateUi();
        }

        private void Unpair()
        {
            if (!BridgeSettings.IsPaired && Bridge.State != BridgeState.Pairing) return;
            if (!FlightActionsConfirm("Unpair ground station",
                    "Remove the pairing with the AeroAid cloud? App users will no longer see this station until it is paired again."))
                return;
            try
            {
                Bridge.Unpair();
            }
            catch (InvalidOperationException ex)
            {
                CustomMessageBox.Show(ex.Message, BrandingManager.AppName);
            }

            UpdateUi();
        }

        private void SaveProfile()
        {
            if (drop.Value > cruise.Value)
            {
                CustomMessageBox.Show("The drop altitude cannot be above the cruise altitude.", BrandingManager.AppName);
                return;
            }

            BridgeSettings.CruiseAltitude = (double)cruise.Value;
            BridgeSettings.DropAltitude = (double)drop.Value;
            BridgeSettings.HoverSeconds = (int)hover.Value;
            AeroSettings.Save();
            Bridge.ApplyMissionSettings();
            CustomMessageBox.Show("Mission profile saved. It applies to the next authorised delivery.", BrandingManager.AppName);
        }

        private async Task Run(Func<string, Task<string>> action)
        {
            var id = SelectedId();
            if (id == null || busy) return;
            busy = true;
            UpdateUi();
            try
            {
                var err = await action(id);
                if (err != null && err != "cancelled" && !err.EndsWith("cancelled.") && err != "Not authorised.")
                    CustomMessageBox.Show(err, BrandingManager.AppName + " - Delivery");
            }
            catch (Exception ex)
            {
                CustomMessageBox.Show("The action failed: " + ex.Message, BrandingManager.AppName);
            }
            finally
            {
                busy = false;
                UpdateUi();
            }
        }

        private string SelectedId() => list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag as string : null;

        // ------------------------------------------------------------------ rendering

        private void UpdateUi()
        {
            if (IsDisposed) return;
            var p = BrandingManager.Palette;
            var st = Bridge.State;
            var t = TelemetryManager.Latest;

            link.SetValue(st == BridgeState.Online ? "Online" : st.ToString(),
                st == BridgeState.Online ? StatusLevel.Ok
                : st == BridgeState.Error ? StatusLevel.Critical
                : st == BridgeState.Disabled || st == BridgeState.Unpaired ? StatusLevel.Unavailable
                : StatusLevel.Warning);
            station.SetValue(BridgeSettings.IsPaired ? (string.IsNullOrEmpty(Bridge.StationName) ? BridgeSettings.StationName : Bridge.StationName) : "Not paired",
                StatusLevel.Unavailable);
            accepting.SetValue(Mgr.Accepting ? "Accepting" : "Paused", Mgr.Accepting ? StatusLevel.Ok : StatusLevel.Warning);
            var reasons = Mgr.Readiness().Where(r => r.Code != "MISSION_ACTIVE" && r.Code != "NOT_ACCEPTING").ToList();
            ready.SetValue(reasons.Count == 0 ? "Ready" : "Not ready", reasons.Count == 0 ? StatusLevel.Ok : StatusLevel.Critical);
            var a = Mgr.Active;
            active.SetValue(a == null ? "None" : Label(a.Status), a == null ? StatusLevel.Unavailable : StatusLevel.Warning);

            connectBtn.Text = st == BridgeState.Online || st == BridgeState.Connecting || st == BridgeState.Offline ? "Disconnect" : "Connect";
            connectBtn.ButtonStyle = connectBtn.Text == "Connect" ? AeroButtonStyle.Primary : AeroButtonStyle.Secondary;
            acceptBtn.Text = Mgr.Accepting ? "Pause requests" : "Accept requests";

            string error = null;
            if (st == BridgeState.Error || st == BridgeState.Offline) error = Bridge.StatusText;
            else if (st == BridgeState.Online && reasons.Count > 0) error = "Not ready for deliveries: " + BridgeReadiness.Summary(reasons);
            banner.Text = error ?? "";
            banner.Height = error == null ? 0 : 34;
            banner.BackColor = st == BridgeState.Offline ? Color.FromArgb(0x4A, 0x3C, 0x12) : Color.FromArgb(0x4A, 0x1E, 0x1C);

            if (Bridge.PairingCode != null)
            {
                var left = Bridge.PairingExpires - DateTime.UtcNow;
                codeLabel.Text = Bridge.PairingCode + (left.TotalSeconds > 0 ? $"   ({(int)left.TotalMinutes}:{left.Seconds:00})" : "");
                pairPanel.Visible = true;
            }
            else
            {
                codeLabel.Text = st == BridgeState.Pairing ? "..." : BridgeSettings.IsPaired ? "Paired (" + BridgeSettings.PairedServerUrl + ")" : "-";
            }

            RenderList(t);

            var sel = Mgr.Get(SelectedId());
            var online = st == BridgeState.Online;
            authorizeBtn.Enabled = !busy && online && sel != null && sel.Status == "pending" && Mgr.ActiveId == null;
            launchBtn.Enabled = !busy && online && sel != null && sel.Status == "authorized" && Mgr.ActiveId == sel.Id;
            rejectBtn.Enabled = !busy && online && sel != null && (sel.Status == "pending" || sel.Status == "authorized");
            abortBtn.Enabled = !busy && sel != null && Mgr.ActiveId == sel.Id;
            details.Text = sel == null
                ? "Select a request to see its details."
                : $"{sel.PayloadLabel} for {(string.IsNullOrEmpty(sel.UserName) ? "app user" : sel.UserName)}  -  {Label(sel.Status)}\n" +
                  $"Location {sel.Lat:0.000000}, {sel.Lng:0.000000} (±{sel.AccuracyM:0} m)" +
                  (string.IsNullOrEmpty(sel.Notes) ? "" : $"\nNotes: {sel.Notes}") +
                  (string.IsNullOrEmpty(sel.Message) ? "" : $"\n{sel.Message}");
            details.ForeColor = p.Text;
        }

        private void RenderList(TelemetrySnapshot t)
        {
            var items = Mgr.Requests.Take(50).ToList();
            var selected = SelectedId();
            rendering = true;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                var now = Bridge.ServerNowMs();
                foreach (var r in items)
                {
                    var dist = t.HasPosition ? Geo.DistanceM(t.Lat, t.Lng, r.Lat, r.Lng).ToString("0") + " m" : "--";
                    var expires = r.ExpiresAt.HasValue && !r.IsTerminal
                        ? TimeSpan.FromMilliseconds(Math.Max(0, r.ExpiresAt.Value - now)).ToString(@"m\:ss")
                        : "";
                    var item = new ListViewItem(new[]
                    {
                        DateTimeOffset.FromUnixTimeMilliseconds(r.CreatedAt).LocalDateTime.ToString("HH:mm:ss"),
                        string.IsNullOrEmpty(r.UserName) ? "app user" : r.UserName,
                        r.PayloadLabel, dist, Label(r.Status), expires
                    }) { Tag = r.Id };
                    if (r.Status == "pending") item.ForeColor = BrandingManager.Palette.Accent;
                    else if (r.IsTerminal) item.ForeColor = BrandingManager.Palette.Muted;
                    else item.ForeColor = BrandingManager.Palette.StatusOk;
                    list.Items.Add(item);
                    if (r.Id == selected) item.Selected = true;
                }

                if (list.SelectedItems.Count == 0 && list.Items.Count > 0 && selected == null)
                    list.Items[0].Selected = true;
            }
            finally
            {
                list.EndUpdate();
                rendering = false;
            }
        }

        private static string Label(string status)
        {
            switch (status)
            {
                case "pending": return "Waiting for you";
                case "authorized": return "Authorised - ready to launch";
                case "launching": return "Launching";
                case "en_route": return "En route";
                case "arrived": return "Over the destination";
                case "returning": return "Returning";
                case "completed": return "Completed";
                case "rejected": return "Rejected";
                case "cancelled": return "Cancelled by requester";
                case "expired": return "Expired";
                case "aborted": return "Aborted";
                case "failed": return "Failed";
                default: return status;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) refresh.Dispose();
            base.Dispose(disposing);
        }
    }
}
