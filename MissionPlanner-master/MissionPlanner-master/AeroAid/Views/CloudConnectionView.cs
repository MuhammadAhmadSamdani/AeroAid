using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using MissionPlanner.AeroAid.Branding;
using MissionPlanner.AeroAid.Cloud;
using MissionPlanner.AeroAid.UI;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Views
{
    /// <summary>
    /// Cloud Connection: Firebase link status, station sign-in and pairing, incoming delivery requests with operator
    /// approval, mission status, configuration and diagnostics.
    /// </summary>
    public class CloudConnectionView : AeroScreen
    {
        private static CloudConnectionManager M => CloudConnectionManager.Instance;

        private readonly StatusTile tFirebase = new StatusTile { Caption = "Firebase" };
        private readonly StatusTile tDrone = new StatusTile { Caption = "Drone" };
        private readonly StatusTile tWebsite = new StatusTile { Caption = "Website" };
        private readonly StatusTile tStation = new StatusTile { Caption = "Station ID" };
        private readonly StatusTile tSync = new StatusTile { Caption = "Last sync" };
        private readonly StatusTile tMission = new StatusTile { Caption = "Mission" };
        private readonly StatusTile tAwaiting = new StatusTile { Caption = "Awaiting approval" };
        private readonly StatusTile tMode = new StatusTile { Caption = "Mode" };

        private readonly AeroButton btnConnect, btnTest, btnCopyUrl;
        private readonly Label stateDetail = AeroDraw.Caption("", 9f);
        private readonly ListView requestList;
        private readonly Label requestDetail = AeroDraw.Body("", 9f);
        private readonly AeroButton btnApprove, btnLaunch, btnReject, btnAbort, btnDelivered, btnFailed;
        private readonly VehicleMap map = new VehicleMap { Dock = DockStyle.Fill };
        private readonly ListBox logList;

        // account / pairing
        private readonly Label accountInfo = AeroDraw.Body("", 9f);
        private readonly TextBox email = AeroDraw.TextBox();
        private readonly TextBox password = AeroDraw.TextBox("", true);
        private readonly AeroButton btnSignIn, btnSignOut;
        private readonly Label pairingCode = AeroDraw.Title("----", 20f);
        private readonly Label pairingExpiry = AeroDraw.Caption("", 8.5f);
        private readonly AeroButton btnPair;
        private readonly ListView clientList;

        // configuration
        private readonly TextBox cfgStation = AeroDraw.TextBox();
        private readonly TextBox cfgName = AeroDraw.TextBox();
        private readonly TextBox cfgWebsite = AeroDraw.TextBox();
        private readonly TextBox cfgDbUrl = AeroDraw.TextBox();
        private readonly TextBox cfgApiKey = AeroDraw.TextBox();
        private readonly NumericUpDown cfgRadius = AeroDraw.Number(3000, 50, 20000, 0, 100);
        private readonly NumericUpDown cfgRange = AeroDraw.Number(3000, 50, 20000, 0, 100);
        private readonly CheckBox cfgFixed = AeroDraw.Check("Fixed operating-area centre", false);
        private readonly NumericUpDown cfgLat = AeroDraw.Number(0, -90, 90, 6, 0.0001m);
        private readonly NumericUpDown cfgLng = AeroDraw.Number(0, -180, 180, 6, 0.0001m);
        private readonly NumericUpDown cfgCruise = AeroDraw.Number(30, 5, 120, 0, 1);
        private readonly NumericUpDown cfgDrop = AeroDraw.Number(10, 2, 60, 0, 1);
        private readonly NumericUpDown cfgHover = AeroDraw.Number(20, 0, 300, 0, 5);
        private readonly CheckBox cfgSim = AeroDraw.Check("Simulation mode (simulated aircraft, sim-* station only)", false);
        private readonly CheckBox cfgAuto = AeroDraw.Check("Connect automatically at start-up", true);

        private readonly Timer refreshTimer = new Timer { Interval = 1000 };
        private string selectedId;
        private CloudLogEntry shownLogLast;
        private bool busy;

        public CloudConnectionView() : base("Cloud Connection", "Firebase link to the AeroAid web app: delivery requests, live telemetry and pairing")
        {
            var p = BrandingManager.Palette;

            btnConnect = AeroDraw.Button("Connect", AeroIcons.Cloud, AeroButtonStyle.Primary, 150);
            btnTest = AeroDraw.Button("Test Connection", AeroIcons.Check, AeroButtonStyle.Secondary, 170);
            btnCopyUrl = AeroDraw.Button("Copy Website URL", AeroIcons.Copy, AeroButtonStyle.Ghost, 180);
            HeaderTools.Controls.Add(btnConnect);
            HeaderTools.Controls.Add(btnTest);
            HeaderTools.Controls.Add(btnCopyUrl);
            btnConnect.Click += async (s, e) => await ToggleConnect();
            btnTest.Click += async (s, e) => await RunTest();
            btnCopyUrl.Click += (s, e) => CopyWebsiteUrl();

            var statusRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = p.Background, Padding = new Padding(0, 0, 0, 2) };
            foreach (var t in new[] { tFirebase, tDrone, tWebsite, tStation, tSync, tMission, tAwaiting, tMode })
            {
                t.Size = new Size(160, 62);
                statusRow.Controls.Add(t);
            }

            stateDetail.Dock = DockStyle.Top;
            stateDetail.Padding = new Padding(6, 2, 0, 6);
            stateDetail.AutoSize = false;
            stateDetail.Height = 24;

            // ---------------- requests + map (left), station panels (right)
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, Height = 940, ColumnCount = 2, BackColor = p.Background };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 440));

            var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, BackColor = p.Background, Margin = new Padding(0) };
            left.RowStyles.Add(new RowStyle(SizeType.Absolute, 510));
            left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var reqCard = new AeroCard { Title = "Incoming delivery requests", Glyph = AeroIcons.Mission, Dock = DockStyle.Fill };
            requestList = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                BackColor = p.Surface,
                ForeColor = p.Text,
                BorderStyle = BorderStyle.None,
                Font = AeroDraw.UiFont(9f)
            };
            requestList.Columns.Add("Received", 80);
            requestList.Columns.Add("Request", 80);
            requestList.Columns.Add("Status", 140);
            requestList.Columns.Add("Destination", 170);
            requestList.Columns.Add("Accuracy", 70);
            requestList.Columns.Add("Distance", 80);
            requestList.Columns.Add("Expires", 70);
            requestList.SelectedIndexChanged += (s, e) =>
            {
                selectedId = requestList.SelectedItems.Count > 0 ? (string)requestList.SelectedItems[0].Tag : null;
                RefreshRequestDetail();
                var r = M?.Processor?.Get(selectedId);
                if (r != null && Cloud.Geo.IsValidLatLng(r.Latitude, r.Longitude)) map.ShowPoint(r.Latitude, r.Longitude);
            };

            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 96, WrapContents = true, BackColor = p.Surface, Padding = new Padding(0, 6, 0, 0) };
            btnApprove = AeroDraw.Button("Approve", AeroIcons.Check, AeroButtonStyle.Primary, 118);
            btnLaunch = AeroDraw.Button("Launch", AeroIcons.Takeoff, AeroButtonStyle.Primary, 112);
            btnReject = AeroDraw.Button("Reject", AeroIcons.Cancel, AeroButtonStyle.Secondary, 106);
            btnAbort = AeroDraw.Button("Abort / RTL", AeroIcons.Home, AeroButtonStyle.Danger, 150);
            btnDelivered = AeroDraw.Button("Mark delivered", AeroIcons.Check, AeroButtonStyle.Ghost, 168);
            btnFailed = AeroDraw.Button("Mark failed", AeroIcons.Cancel, AeroButtonStyle.Ghost, 146);
            actions.Controls.AddRange(new Control[] { btnApprove, btnLaunch, btnReject, btnAbort, btnDelivered, btnFailed });
            btnApprove.Click += async (s, e) => await Run(p2 => p2.ApproveAsync(selectedId), "Approve");
            btnLaunch.Click += async (s, e) => await Run(p2 => p2.LaunchAsync(selectedId), "Launch");
            btnReject.Click += async (s, e) =>
            {
                var reason = Prompt("Reject request", "Reason shown to the requester:", "Rejected by the Ground Station operator");
                if (reason != null) await Run(p2 => p2.RejectAsync(selectedId, reason), "Reject");
            };
            btnAbort.Click += async (s, e) => await Run(p2 => p2.AbortAsync(selectedId), "Abort");
            btnDelivered.Click += async (s, e) => await Run(p2 => p2.MarkFinishedAsync(selectedId, true, null), "Mark delivered");
            btnFailed.Click += async (s, e) =>
            {
                var reason = Prompt("Mark failed", "Reason shown to the requester:", "Delivery could not be completed");
                if (reason != null) await Run(p2 => p2.MarkFinishedAsync(selectedId, false, reason), "Mark failed");
            };

            requestDetail.Dock = DockStyle.Bottom;
            requestDetail.AutoSize = false;
            requestDetail.Height = 150;
            requestDetail.Padding = new Padding(2, 6, 2, 0);

            reqCard.Controls.Add(requestList);
            reqCard.Controls.Add(requestDetail);
            reqCard.Controls.Add(actions);
            left.Controls.Add(reqCard, 0, 0);

            var mapCard = new AeroCard { Title = "Destination map", Glyph = AeroIcons.Mission, Dock = DockStyle.Fill };
            var follow = AeroDraw.Check("Follow drone", false);
            follow.Dock = DockStyle.Bottom;
            follow.CheckedChanged += (s, e) => map.FollowVehicle = follow.Checked;
            map.FollowVehicle = false;
            mapCard.Controls.Add(map);
            mapCard.Controls.Add(follow);
            left.Controls.Add(mapCard, 0, 1);
            grid.Controls.Add(left, 0, 0);

            var right = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = p.Background };
            right.Controls.Add(AccountCard(out btnSignIn, out btnSignOut));
            right.Controls.Add(PairingCard(out btnPair, out clientList));
            right.Controls.Add(ConfigCard());
            grid.Controls.Add(right, 1, 0);

            // ---------------- diagnostics
            var diag = new AeroCard { Title = "Connection diagnostics", Glyph = AeroIcons.Telemetry, Dock = DockStyle.Top, Height = 260 };
            logList = new ListBox
            {
                Dock = DockStyle.Fill, BackColor = p.Surface, ForeColor = p.Text, BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 8.75f), HorizontalScrollbar = true, IntegralHeight = false
            };
            var diagBar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, BackColor = p.Surface, Padding = new Padding(0, 6, 0, 0) };
            var copyDiag = AeroDraw.Button("Copy diagnostics", AeroIcons.Copy, AeroButtonStyle.Ghost, 170);
            copyDiag.Click += (s, e) => CopyDiagnostics();
            diagBar.Controls.Add(copyDiag);
            diag.Controls.Add(logList);
            diag.Controls.Add(diagBar);

            Body.Controls.Add(diag);
            Body.Controls.Add(grid);
            Body.Controls.Add(stateDetail);
            Body.Controls.Add(statusRow);

            refreshTimer.Tick += (s, e) => RefreshAll();
            LoadConfig();
        }

        // ================================================================== cards

        private Control AccountCard(out AeroButton signIn, out AeroButton signOut)
        {
            var p = BrandingManager.Palette;
            var card = new AeroCard { Title = "Station account", Glyph = AeroIcons.Lock, Width = 396, Height = 292 };
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = p.Surface };
            accountInfo.MaximumSize = new Size(366, 0);
            accountInfo.AutoSize = true;
            email.Width = password.Width = 356;
            var help = AeroDraw.Caption("Firebase e-mail/password of the station-owner account. The password is not stored.", 8.5f);
            help.MaximumSize = new Size(366, 0);
            signIn = AeroDraw.Button("Sign in", AeroIcons.Unlock, AeroButtonStyle.Primary, 130);
            signOut = AeroDraw.Button("Sign out", AeroIcons.Lock, AeroButtonStyle.Secondary, 130);
            var row = new FlowLayoutPanel { AutoSize = true, BackColor = p.Surface, Margin = new Padding(0) };
            row.Controls.Add(signIn);
            row.Controls.Add(signOut);
            flow.Controls.AddRange(new Control[] { accountInfo, AeroDraw.Caption("E-mail", 8.5f), email, AeroDraw.Caption("Password", 8.5f), password, row, help });
            card.Controls.Add(flow);
            signIn.Click += async (s, e) => await SignIn();
            signOut.Click += async (s, e) =>
            {
                if (M.Processor?.ActiveId != null &&
                    !Flight.FlightActions.Confirm("Sign out", "A delivery is active. Signing out stops cloud updates to the requester. Continue?"))
                    return;
                await M.SignOutAsync();
                RefreshAll();
            };
            password.KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SignIn(); }
            };
            return card;
        }

        private Control PairingCard(out AeroButton pair, out ListView list)
        {
            var p = BrandingManager.Palette;
            var card = new AeroCard { Title = "Website pairing", Glyph = AeroIcons.People, Width = 396, Height = 330 };
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 92, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = p.Surface };
            pairingCode.ForeColor = p.Accent;
            pairingCode.Font = new Font("Consolas", 22f, FontStyle.Bold);
            pair = AeroDraw.Button("New pairing code", AeroIcons.Refresh, AeroButtonStyle.Secondary, 180);
            var row = new FlowLayoutPanel { AutoSize = true, BackColor = p.Surface, Margin = new Padding(0) };
            row.Controls.Add(pairingCode);
            row.Controls.Add(pair);
            top.Controls.Add(row);
            top.Controls.Add(pairingExpiry);
            list = new ListView
            {
                Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable, BackColor = p.Surface, ForeColor = p.Text, BorderStyle = BorderStyle.None,
                Font = AeroDraw.UiFont(8.75f)
            };
            list.Columns.Add("Website user", 190);
            list.Columns.Add("Status", 90);
            list.Columns.Add("Paired", 80);
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, BackColor = p.Surface, Padding = new Padding(0, 6, 0, 0) };
            var revoke = AeroDraw.Button("Revoke", AeroIcons.Cancel, AeroButtonStyle.Secondary, 120);
            var block = AeroDraw.Button("Block", AeroIcons.Lock, AeroButtonStyle.Danger, 110);
            bar.Controls.Add(revoke);
            bar.Controls.Add(block);
            card.Controls.Add(list);
            card.Controls.Add(top);
            card.Controls.Add(bar);
            pair.Click += async (s, e) =>
            {
                try
                {
                    await M.GeneratePairingCodeAsync();
                }
                catch (Exception ex)
                {
                    Show("Pairing code", ex.Message);
                }

                RefreshAll();
            };
            var lv = list;
            Func<bool, Task> revokeAction = async b =>
            {
                if (lv.SelectedItems.Count == 0) { Show("Pairing", "Select a website user first."); return; }
                var uid = (string)lv.SelectedItems[0].Tag;
                if (!Flight.FlightActions.Confirm(b ? "Block user" : "Revoke pairing",
                        (b ? "BLOCK" : "Revoke the pairing of") + " website user " + uid + "?\nThey can no longer see telemetry or submit requests" +
                        (b ? " and cannot pair again." : " until they pair again with a new code.")))
                    return;
                try
                {
                    await M.RevokeClientAsync(uid, b);
                }
                catch (Exception ex)
                {
                    Show("Pairing", ex.Message);
                }

                RefreshAll();
            };
            revoke.Click += async (s, e) => await revokeAction(false);
            block.Click += async (s, e) => await revokeAction(true);
            return card;
        }

        private Control ConfigCard()
        {
            var p = BrandingManager.Palette;
            var card = new AeroCard { Title = "Configuration", Glyph = AeroIcons.Settings, Width = 396, Height = 720 };
            var g = AeroDraw.FormGrid();
            g.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, 150);
            foreach (var tb in new[] { cfgStation, cfgName, cfgWebsite, cfgDbUrl, cfgApiKey }) tb.Width = 220;
            cfgApiKey.UseSystemPasswordChar = true;
            AeroDraw.AddRow(g, "Station ID", cfgStation);
            AeroDraw.AddRow(g, "Station name", cfgName);
            AeroDraw.AddRow(g, "Website URL", cfgWebsite);
            AeroDraw.AddRow(g, "Database URL", cfgDbUrl);
            AeroDraw.AddRow(g, "Web API key", cfgApiKey);
            AeroDraw.AddRow(g, "Area radius (m)", cfgRadius);
            AeroDraw.AddRow(g, "Max range (m)", cfgRange);
            AeroDraw.AddRow(g, "", cfgFixed);
            AeroDraw.AddRow(g, "Area centre lat", cfgLat);
            AeroDraw.AddRow(g, "Area centre lng", cfgLng);
            AeroDraw.AddRow(g, "Cruise alt (m)", cfgCruise);
            AeroDraw.AddRow(g, "Drop alt (m)", cfgDrop);
            AeroDraw.AddRow(g, "Hover at drop (s)", cfgHover);
            cfgLat.Width = cfgLng.Width = 140;
            cfgSim.MaximumSize = new Size(380, 0);
            var save = AeroDraw.Button("Save configuration", AeroIcons.Save, AeroButtonStyle.Primary, 200);
            save.Click += (s, e) => SaveConfig();
            var note = AeroDraw.Caption("Only the public Firebase web configuration is stored here. Service-account keys are never used.", 8.5f);
            note.MaximumSize = new Size(380, 0);
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = p.Surface };
            flow.Controls.AddRange(new Control[] { g, cfgSim, cfgAuto, save, note });
            card.Controls.Add(flow);
            return card;
        }

        // ================================================================== config

        private void LoadConfig()
        {
            cfgStation.Text = CloudSettings.StationId;
            cfgName.Text = CloudSettings.StationName;
            cfgWebsite.Text = CloudSettings.WebsiteUrl;
            cfgDbUrl.Text = CloudSettings.DatabaseUrl;
            cfgApiKey.Text = CloudSettings.ApiKey;
            Set(cfgRadius, CloudSettings.AreaRadiusM);
            Set(cfgRange, CloudSettings.MaxRangeM);
            cfgFixed.Checked = CloudSettings.AreaFixedCentre;
            Set(cfgLat, CloudSettings.AreaCentreLat);
            Set(cfgLng, CloudSettings.AreaCentreLng);
            Set(cfgCruise, CloudSettings.CruiseAltitude);
            Set(cfgDrop, CloudSettings.DropAltitude);
            Set(cfgHover, CloudSettings.HoverSeconds);
            cfgSim.Checked = CloudSettings.SimulationMode;
            cfgAuto.Checked = CloudSettings.AutoConnect;
            email.Text = CloudSettings.Email;
        }

        private static void Set(NumericUpDown n, double v) => n.Value = Math.Max(n.Minimum, Math.Min(n.Maximum, (decimal)v));

        private void SaveConfig()
        {
            var station = cfgStation.Text.Trim().ToLowerInvariant();
            if (!CloudProtocol.IsValidStationId(station)) { Show("Configuration", "Station ID must be 3-32 lower-case letters, digits or '-'."); return; }
            if (cfgSim.Checked && !CloudProtocol.IsSimulatorStation(station))
            {
                Show("Configuration", "Simulation mode only runs on a simulator station ID starting with \"sim-\" (e.g. sim-01).\n" +
                                      "It never publishes simulated data for the real station " + station + ".");
                return;
            }

            if (cfgDrop.Value >= cfgCruise.Value) { Show("Configuration", "Drop altitude must be below the cruise altitude."); return; }
            var url = cfgWebsite.Text.Trim();
            if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")))
            { Show("Configuration", "Website URL must start with https://"); return; }
            if (M?.IsRunning == true && (station != CloudSettings.StationId || cfgSim.Checked != CloudSettings.SimulationMode))
            { Show("Configuration", "Disconnect before changing the station ID or simulation mode."); return; }

            CloudSettings.StationId = station;
            CloudSettings.StationName = cfgName.Text.Trim();
            CloudSettings.WebsiteUrl = url;
            CloudSettings.DatabaseUrl = cfgDbUrl.Text;
            CloudSettings.ApiKey = cfgApiKey.Text;
            CloudSettings.AreaRadiusM = (double)cfgRadius.Value;
            CloudSettings.MaxRangeM = (double)cfgRange.Value;
            CloudSettings.AreaFixedCentre = cfgFixed.Checked;
            CloudSettings.AreaCentreLat = (double)cfgLat.Value;
            CloudSettings.AreaCentreLng = (double)cfgLng.Value;
            CloudSettings.CruiseAltitude = (double)cfgCruise.Value;
            CloudSettings.DropAltitude = (double)cfgDrop.Value;
            CloudSettings.HoverSeconds = (int)cfgHover.Value;
            CloudSettings.SimulationMode = cfgSim.Checked;
            CloudSettings.AutoConnect = cfgAuto.Checked;
            try
            {
                AeroSettings.Save();
            }
            catch (Exception ex)
            {
                Show("Configuration", "Could not save: " + ex.Message);
                return;
            }

            if (M?.Processor != null) M.Processor.Options = DeliveryOptions.FromSettings();
            if (M?.Config != null) M.Config.WebsiteUrl = url;
            M?.Log.Add("info", "Configuration saved");
            RefreshAll();
        }

        // ================================================================== actions

        private async Task SignIn()
        {
            if (busy) return;
            if (string.IsNullOrWhiteSpace(email.Text) || string.IsNullOrEmpty(password.Text))
            {
                Show("Sign in", "Enter the station account e-mail and password.");
                return;
            }

            busy = true;
            btnSignIn.Enabled = false;
            try
            {
                var err = await M.SignInAsync(CloudConfig.FromSettings(), email.Text.Trim(), password.Text);
                password.Text = "";
                if (err != null) Show("Sign in", err);
                else if (!M.IsRunning) M.Connect(CloudConfig.FromSettings());
            }
            finally
            {
                busy = false;
                btnSignIn.Enabled = true;
                RefreshAll();
            }
        }

        private async Task ToggleConnect()
        {
            if (M.IsRunning)
            {
                if (M.Processor?.ActiveId != null &&
                    !Flight.FlightActions.Confirm("Disconnect", "A delivery is active. Disconnecting stops status updates to the requester " +
                                                                "(the drone keeps flying its mission). Disconnect anyway?"))
                    return;
                btnConnect.Enabled = false;
                await M.DisconnectAsync();
                btnConnect.Enabled = true;
            }
            else
            {
                if (M.State == CloudState.SignInRequired || !M.HasSignIn)
                {
                    Show("Connect", "Sign in with the station account first (Station account card).");
                    email.Focus();
                }

                M.Connect(CloudConfig.FromSettings());
            }

            RefreshAll();
        }

        private async Task RunTest()
        {
            btnTest.Enabled = false;
            try
            {
                var results = await M.TestConnectionAsync(CloudConfig.FromSettings());
                var sb = new StringBuilder();
                foreach (var r in results) sb.AppendLine(r.ToString());
                Show("Test connection", sb.ToString());
            }
            catch (Exception ex)
            {
                Show("Test connection", ex.Message);
            }
            finally
            {
                btnTest.Enabled = true;
                RefreshAll();
            }
        }

        private void CopyWebsiteUrl()
        {
            var url = CloudSettings.WebsiteUrl;
            if (string.IsNullOrEmpty(url))
            {
                Show("Website URL", "Set the website URL in Configuration first.");
                return;
            }

            try
            {
                Clipboard.SetText(url);
                M?.Log.Add("info", "Website URL copied: " + url);
            }
            catch (Exception ex)
            {
                Show("Website URL", url + "\n\n(Could not use the clipboard: " + ex.Message + ")");
            }
        }

        private void CopyDiagnostics()
        {
            var sb = new StringBuilder();
            sb.AppendLine("AeroAid cloud diagnostics " + DateTime.Now.ToString("u"));
            sb.AppendLine("State: " + M.State + " - " + M.StateDetail);
            sb.AppendLine("Station: " + CloudSettings.StationId + (CloudSettings.SimulationMode ? " (simulation)" : ""));
            sb.AppendLine("Account: " + (M.Email ?? "-") + " uid " + (M.Uid ?? "-"));
            sb.AppendLine("Latency: " + M.LatencyMs + " ms, clock offset " + M.ServerOffsetMs + " ms, reconnects " + M.ReconnectCount + ", queued events " + M.PendingEvents);
            foreach (var e in M.Log.Entries) sb.AppendLine(e.ToString());
            try
            {
                Clipboard.SetText(sb.ToString());
            }
            catch (Exception ex)
            {
                Show("Diagnostics", ex.Message);
            }
        }

        private async Task Run(Func<DeliveryRequestProcessor, Task<string>> action, string name)
        {
            var proc = M?.Processor;
            if (proc == null || selectedId == null) { Show(name, "Select a request first."); return; }
            if (busy) return;
            busy = true;
            SetActionsEnabled(false);
            try
            {
                var err = await action(proc);
                if (err != null) Show(name, err);
            }
            catch (Exception ex)
            {
                Show(name, ex.Message);
            }
            finally
            {
                busy = false;
                RefreshAll();
            }
        }

        private static void Show(string title, string text) => CustomMessageBox.Show(text, BrandingManager.AppName + " - " + title);

        private static string Prompt(string title, string caption, string def)
        {
            using (var f = new Form { Text = BrandingManager.AppName + " - " + title, Width = 460, Height = 170, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, BackColor = BrandingManager.Palette.Surface, ForeColor = BrandingManager.Palette.Text })
            {
                var l = AeroDraw.Caption(caption, 9f);
                l.Location = new Point(12, 12);
                l.AutoSize = true;
                var tb = AeroDraw.TextBox(def);
                tb.Location = new Point(12, 36);
                tb.Width = 420;
                tb.MaxLength = 250;
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(270, 80), Width = 75 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(355, 80), Width = 75 };
                f.Controls.AddRange(new Control[] { l, tb, ok, cancel });
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                return f.ShowDialog() == DialogResult.OK ? tb.Text.Trim() : null;
            }
        }

        // ================================================================== refresh

        protected override void OnScreenActivated()
        {
            if (M != null) M.Updated += RefreshAll;
            refreshTimer.Start();
            RefreshAll();
        }

        protected override void OnScreenDeactivated()
        {
            if (M != null) M.Updated -= RefreshAll;
            refreshTimer.Stop();
        }

        private static string Ago(DateTime? utc)
        {
            if (!utc.HasValue) return "never";
            var s = (DateTime.UtcNow - utc.Value).TotalSeconds;
            return s < 2 ? "just now" : s < 120 ? ((int)s) + " s ago" : s < 7200 ? ((int)(s / 60)) + " min ago" : utc.Value.ToLocalTime().ToString("HH:mm");
        }

        public void RefreshAll()
        {
            if (IsDisposed || M == null) return;
            var m = M;
            var st = m.State;
            var level = st == CloudState.Online ? StatusLevel.Ok
                : st == CloudState.Connecting || st == CloudState.Reconnecting ? StatusLevel.Warning
                : st == CloudState.Disconnected ? StatusLevel.Unavailable : StatusLevel.Critical;
            tFirebase.SetValue(st == CloudState.Online ? "Online" : st == CloudState.SignInRequired ? "Sign in" : st == CloudState.NotOwner ? "Not owner" : st.ToString(), level);
            stateDetail.Text = m.StateDetail + (m.LastError != null && st != CloudState.Online ? "" : "") +
                               (st == CloudState.Online ? $"   ·   latency {m.LatencyMs} ms   ·   reconnects {m.ReconnectCount}   ·   queued events {m.PendingEvents}" : "");
            stateDetail.ForeColor = StatusColors.For(level == StatusLevel.Unavailable ? StatusLevel.Unavailable : level);

            var t = m.Vehicle?.Capture();
            tDrone.SetValue(t == null ? "--" : t.HasHeartbeat ? (m.Vehicle.IsSimulated ? "Simulated" : "Connected") : t.Connected ? "No heartbeat" : "Disconnected",
                t == null ? StatusLevel.Unavailable : t.HasHeartbeat ? StatusLevel.Ok : StatusLevel.Critical);

            var users = m.Clients.Values.Count(c => !(c["revoked"]?.Type == JTokenType.Boolean && (bool)c["revoked"]));
            var web = m.WebsiteReachable == true ? "Reachable" : m.WebsiteReachable == false ? "Unreachable" : "Not checked";
            tWebsite.SetValue(web + " · " + users + " user" + (users == 1 ? "" : "s"),
                m.WebsiteReachable == true ? StatusLevel.Ok : m.WebsiteReachable == false ? StatusLevel.Warning : StatusLevel.Unavailable);
            tStation.SetValue(m.Config?.StationId ?? CloudSettings.StationId, st == CloudState.Online ? StatusLevel.Ok : StatusLevel.Unavailable);
            var syncAge = m.LastTelemetrySyncUtc.HasValue ? (DateTime.UtcNow - m.LastTelemetrySyncUtc.Value).TotalSeconds : double.MaxValue;
            tSync.SetValue(Ago(m.LastTelemetrySyncUtc), syncAge < 3 ? StatusLevel.Ok : syncAge < 10 ? StatusLevel.Warning : m.LastTelemetrySyncUtc.HasValue ? StatusLevel.Critical : StatusLevel.Unavailable);
            var proc = m.Processor;
            var ms = proc?.MissionStatusText ?? MissionStatus.Idle;
            tMission.SetValue(ms.Replace('_', ' '), ms == MissionStatus.Idle ? StatusLevel.Unavailable : ms == MissionStatus.Aborted ? StatusLevel.Critical : StatusLevel.Ok);
            var awaiting = proc?.AwaitingCount ?? 0;
            tAwaiting.SetValue(awaiting.ToString(CultureInfo.InvariantCulture), awaiting > 0 ? StatusLevel.Warning : StatusLevel.Unavailable);
            tMode.SetValue(m.Config?.Simulation ?? CloudSettings.SimulationMode ? "SIMULATION" : "Live aircraft",
                (m.Config?.Simulation ?? CloudSettings.SimulationMode) ? StatusLevel.Warning : StatusLevel.Ok);

            btnConnect.Text = m.IsRunning ? "Disconnect" : "Connect";
            btnConnect.ButtonStyle = m.IsRunning ? AeroButtonStyle.Secondary : AeroButtonStyle.Primary;
            accountInfo.Text = m.Uid != null
                ? "Signed in: " + m.Email + "\nUID: " + m.Uid + (st == CloudState.NotOwner ? "\nNOT the owner of " + CloudSettings.StationId + " - see diagnostics." : "")
                : m.HasSignIn ? "Saved sign-in: " + CloudSettings.Email : "Not signed in.";
            accountInfo.ForeColor = st == CloudState.NotOwner ? BrandingManager.Palette.StatusCritical : BrandingManager.Palette.Text;
            btnSignOut.Enabled = m.HasSignIn;

            // pairing
            var now = m.ServerNowMs();
            if (m.PairingCodeValue != null && m.PairingCodeExpiresAt > now)
            {
                pairingCode.Text = PairingCode.Format(m.PairingCodeValue);
                var left = TimeSpan.FromMilliseconds(m.PairingCodeExpiresAt - now);
                pairingExpiry.Text = $"Valid for {(int)left.TotalMinutes}:{left.Seconds:00}. The user enters station \"{m.Config?.StationId}\" and this code in the web app.";
            }
            else
            {
                pairingCode.Text = "----";
                pairingExpiry.Text = "Create a one-time code to pair a website user (valid 10 minutes).";
            }

            pairingExpiry.MaximumSize = new Size(390, 0);
            btnPair.Enabled = st == CloudState.Online;
            RefreshClients();
            RefreshRequests(t);
            RefreshLog();
        }

        private void RefreshClients()
        {
            var m = M;
            var sel = clientList.SelectedItems.Count > 0 ? (string)clientList.SelectedItems[0].Tag : null;
            var rows = m.Clients.OrderByDescending(kv => (long?)kv.Value["pairedAt"] ?? 0).ToList();
            clientList.BeginUpdate();
            try
            {
                while (clientList.Items.Count > rows.Count) clientList.Items.RemoveAt(clientList.Items.Count - 1);
                for (var i = 0; i < rows.Count; i++)
                {
                    var c = rows[i].Value;
                    var name = (string)c["email"] ?? (string)c["displayName"] ?? rows[i].Key;
                    var status = m.Blocked.Contains(rows[i].Key) ? "Blocked" : c["revoked"]?.Type == JTokenType.Boolean && (bool)c["revoked"] ? "Revoked" : "Paired";
                    var paired = c["pairedAt"]?.Type == JTokenType.Integer ? DateTimeOffset.FromUnixTimeMilliseconds((long)c["pairedAt"]).LocalDateTime.ToString("dd MMM HH:mm") : "";
                    if (i >= clientList.Items.Count) clientList.Items.Add(new ListViewItem(new[] { "", "", "" }));
                    var it = clientList.Items[i];
                    it.Tag = rows[i].Key;
                    if (it.SubItems[0].Text != name) it.SubItems[0].Text = name;
                    if (it.SubItems[1].Text != status) it.SubItems[1].Text = status;
                    if (it.SubItems[2].Text != paired) it.SubItems[2].Text = paired;
                    it.Selected = rows[i].Key == sel;
                }
            }
            finally
            {
                clientList.EndUpdate();
            }
        }

        private void RefreshRequests(Telemetry.TelemetrySnapshot t)
        {
            var proc = M.Processor;
            var list = proc?.Requests ?? Array.Empty<DeliveryRequest>();
            var now = M.ServerNowMs();
            requestList.BeginUpdate();
            try
            {
                while (requestList.Items.Count > list.Count) requestList.Items.RemoveAt(requestList.Items.Count - 1);
                for (var i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    var dist = t != null && t.HasHeartbeat && t.HasPosition && Cloud.Geo.IsValidLatLng(r.Latitude, r.Longitude)
                        ? Cloud.Geo.DistanceM(t.Lat, t.Lng, r.Latitude, r.Longitude).ToString("0", CultureInfo.InvariantCulture) + " m" : "--";
                    var exp = RequestStatus.IsPreApproval(r.Status) && r.ExpiresAt > 0
                        ? (r.ExpiresAt > now ? TimeSpan.FromMilliseconds(r.ExpiresAt - now).ToString(@"m\:ss") : "expired") : "";
                    var cells = new[]
                    {
                        r.CreatedAt > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(r.CreatedAt).LocalDateTime.ToString("HH:mm:ss") : "",
                        r.ShortId,
                        (r.Key == proc.ActiveId ? "▶ " : "") + RequestStatus.Label(r.Status),
                        Cloud.Geo.IsValidLatLng(r.Latitude, r.Longitude) ? r.Latitude.ToString("0.00000", CultureInfo.InvariantCulture) + ", " + r.Longitude.ToString("0.00000", CultureInfo.InvariantCulture) : "invalid",
                        double.IsNaN(r.Accuracy) ? "--" : "±" + r.Accuracy.ToString("0", CultureInfo.InvariantCulture) + " m",
                        dist,
                        exp
                    };
                    if (i >= requestList.Items.Count) requestList.Items.Add(new ListViewItem(new string[7]));
                    var it = requestList.Items[i];
                    it.Tag = r.Key;
                    for (var c = 0; c < cells.Length; c++)
                        if (it.SubItems[c].Text != cells[c]) it.SubItems[c].Text = cells[c];
                    var color = r.Status == RequestStatus.AwaitingApproval ? BrandingManager.Palette.Accent
                        : r.IsTerminal ? BrandingManager.Palette.Muted : BrandingManager.Palette.Text;
                    if (it.ForeColor != color) it.ForeColor = color;
                    it.Selected = r.Key == selectedId;
                }
            }
            finally
            {
                requestList.EndUpdate();
            }

            RefreshRequestDetail();
        }

        private void SetActionsEnabled(bool on)
        {
            foreach (var b in new[] { btnApprove, btnLaunch, btnReject, btnAbort, btnDelivered, btnFailed }) b.Enabled = on;
        }

        private void RefreshRequestDetail()
        {
            var proc = M?.Processor;
            var r = proc?.Get(selectedId);
            if (r == null)
            {
                requestDetail.Text = proc == null || proc.Requests.Count == 0
                    ? "No delivery requests yet. Requests submitted from the web app appear here after automatic validation.\n" +
                      "Nothing flies without your approval and a separate, confirmed Launch."
                    : "Select a request to see its details and the pre-flight checks.";
                SetActionsEnabled(false);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Request {r.Key} · user {r.UserId} · {RequestStatus.Label(r.Status)}" + (string.IsNullOrEmpty(r.Message) ? "" : " - " + r.Message));
            if (r.Status == RequestStatus.AwaitingApproval)
            {
                var blockers = proc.ApprovalBlockers(r.Key);
                sb.AppendLine(blockers.Count == 0 ? "✔ Ready to approve: all pre-flight checks pass." : "Cannot approve yet: " + string.Join(" ", blockers));
            }
            else if (r.Key == proc.ActiveId && r.Status == RequestStatus.Approved && !proc.HasLaunched)
            {
                var blockers = proc.LaunchBlockers(r.Key);
                sb.AppendLine(blockers.Count == 0 ? "✔ Mission uploaded. Ready to launch." : "Cannot launch yet: " + string.Join(" ", blockers));
            }

            foreach (var n in proc.NotesFor(r.Key).Reverse().Take(4)) sb.AppendLine(n);
            requestDetail.Text = sb.ToString();

            var active = r.Key == proc.ActiveId;
            var idle = !busy;
            btnApprove.Enabled = idle && r.Status == RequestStatus.AwaitingApproval;
            btnLaunch.Enabled = idle && active && r.Status == RequestStatus.Approved && !proc.HasLaunched;
            btnReject.Enabled = idle && (RequestStatus.IsPreApproval(r.Status) || (r.Status == RequestStatus.Approved && !proc.HasLaunched));
            btnAbort.Enabled = idle && active;
            btnDelivered.Enabled = idle && (r.Status == RequestStatus.Arrived || r.Status == RequestStatus.InProgress);
            btnFailed.Enabled = idle && (r.Status == RequestStatus.Approved || RequestStatus.IsFlying(r.Status));
        }

        private void RefreshLog()
        {
            var entries = M.Log.Entries;
            var last = entries.Count > 0 ? entries[entries.Count - 1] : null;
            if (last == shownLogLast && logList.Items.Count > 0) return;
            logList.BeginUpdate();
            logList.Items.Clear();
            foreach (var e in entries.Reverse().Take(300)) logList.Items.Add(e.ToString());
            logList.EndUpdate();
            shownLogLast = last;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refreshTimer.Dispose();
                if (M != null) M.Updated -= RefreshAll;
            }

            base.Dispose(disposing);
        }
    }
}
