using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using log4net;
using MissionPlanner.AeroAid.Branding;
using MissionPlanner.AeroAid.UI;
using MissionPlanner.AeroAid.Views;
using MissionPlanner.Controls;
using MissionPlanner.Utilities;

namespace MissionPlanner.AeroAid
{
    /// <summary>
    /// Integration point between AeroAid and the stock Mission Planner main window.
    /// Called from a few guarded (#if !LIB) hooks in Program.cs and MainV2.cs.
    /// </summary>
    public static class AeroShell
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public const string ThemeFile = "AeroAid.mpsystheme";

        // Screen names registered with MainSwitcher
        public const string ScreenDashboard = "AeroDashboard";
        public const string ScreenFlightControl = "AeroFlightControl";
        public const string ScreenLiveCamera = "AeroLiveCamera";
        public const string ScreenAiDetection = "AeroAiDetection";
        public const string ScreenTelemetry = "AeroTelemetry";
        public const string ScreenCameraControl = "AeroCameraControl";
        public const string ScreenSettings = "AeroSettings";
        public const string ScreenShortcuts = "AeroShortcuts";
        public const string ScreenAbout = "AeroAbout";
        public const string ScreenVoice = "AeroVoice";
        public const string ScreenCloud = "AeroCloud";

        private static Sidebar sidebar;
        private static Timer syncTimer;
        private static MainV2 main;

        public static Sidebar Sidebar => sidebar;

        /// <summary>Early startup (Program.Main, before the splash is shown): apply branding.</summary>
        public static void ApplyProgramBranding()
        {
            try
            {
                BrandingManager.Load();
                MissionPlanner.Controls.MyButton.GlobalCornerRadius = BrandingManager.CornerRadius;
            }
            catch (Exception ex)
            {
                log.Error("Branding failed to load", ex);
            }
        }

        /// <summary>
        /// First run of AeroAid on this settings file: select the Mustard/Black theme.
        /// After that the user's theme choice (Config > Planner > Theme) is respected.
        /// </summary>
        public static void EnsureDefaultTheme()
        {
            try
            {
                if (!AeroSettings.GetBool("theme.initialized", false))
                {
                    if (System.IO.File.Exists(System.IO.Path.Combine(Settings.GetRunningDirectory(), ThemeFile)))
                        Settings.Instance["theme"] = ThemeFile;
                    else
                        log.Warn(ThemeFile + " not found next to the executable - keeping the current theme");
                    AeroSettings.SetBool("theme.initialized", true);
                }
            }
            catch (Exception ex)
            {
                log.Error("EnsureDefaultTheme failed", ex);
            }
        }

        /// <summary>Registers AeroAid screens and installs the sidebar navigation.</summary>
        public static void Install(MainV2 mainForm, MainSwitcher view)
        {
            main = mainForm;
            try
            {
                RegisterScreens(view);

                // below this the sidebar + page headers/cards no longer fit (verified by resize QA)
                mainForm.MinimumSize = new Size(1024, 680);

                // Safety: any loss of focus of the main window releases all held movement controls.
                MainFormDeactivated += () => Flight.FlightControlManager.Instance.StopAll();
                MainFormDeactivated += () => Camera.CameraPtzManager.Instance.StopAll();

                // Keyboard flight/camera control (gated; see KeyboardControlManager)
                Input.KeyboardControlManager.Instance.Install(mainForm, view);
                MainFormDeactivated += () => Input.KeyboardControlManager.Instance.ReleaseAll();
                FlightControlView.KeyHintsHook = pad => pad.SetHints(
                    d => Input.ShortcutMap.KeyText(Input.ShortcutMap.KeyFor(MoveToAction(d))),
                    Input.ShortcutMap.KeyText(Input.ShortcutMap.KeyFor(Input.ShortcutAction.Stop)));
                mainForm.Deactivate += (s, e) => OnMainFormDeactivated();

                // AI detection runs in the background (waits for video; inactive without a model)
                Vision.DetectionAlertNotifier.Install(mainForm);
                Vision.AiDetectionManager.Instance.ApplySettings();
                // Voice: a detected command only STARTS the validation + confirmation workflow (UI thread).
                // CommandDetected fires once per final utterance; the controller also de-duplicates by utterance id.
                Voice.VoiceCommandEngine.Instance.CommandDetected += u =>
                    AeroDraw.SafeInvoke(mainForm, async () => await Voice.VoiceCommandController.Instance.HandleAsync(u));

                InstallCloud(mainForm);

                mainForm.FormClosing += (s, e) =>
                {
                    // mark the station offline in Firebase (bounded wait, never blocks shutdown for long)
                    try
                    {
                        Cloud.CloudConnectionManager.Instance?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        log.Error("Cloud shutdown failed", ex);
                    }

                    Voice.VoiceCommandEngine.Instance.StopListening();
                    Audio.MicrophoneManager.Instance.TurnOff();
                    Vision.AiDetectionManager.Instance.Stop();
                    Camera.VideoStreamManager.Instance.Stop();
                };

                if (!AeroSettings.UseSidebar)
                    return;

                sidebar = new Sidebar();
                BuildNavigation(sidebar, view);
                mainForm.Controls.Add(sidebar);

                // top bar (connection controls) in the AeroAid palette
                mainForm.MainMenu.BackgroundImage = null;
                mainForm.MainMenu.BackColor = BrandingManager.Palette.Background;
                mainForm.panel1.BackColor = BrandingManager.Palette.Background;

                // The sidebar replaces the stock view buttons; the connect controls stay in the top bar.
                foreach (var item in new ToolStripItem[]
                         {
                             mainForm.MenuFlightData, mainForm.MenuFlightPlanner, mainForm.MenuInitConfig,
                             mainForm.MenuConfigTune, mainForm.MenuSimulation, mainForm.MenuHelp
                         })
                    item.Visible = false;

                syncTimer = new Timer { Interval = 250 };
                syncTimer.Tick += (s, e) =>
                {
                    var name = view.current?.Name;
                    if (name != null)
                        sidebar.SetActive(name);
                };
                syncTimer.Start();
            }
            catch (Exception ex)
            {
                log.Error("AeroAid shell install failed - stock Mission Planner navigation remains available", ex);
                foreach (var item in new ToolStripItem[]
                         {
                             mainForm.MenuFlightData, mainForm.MenuFlightPlanner, mainForm.MenuInitConfig,
                             mainForm.MenuConfigTune, mainForm.MenuSimulation, mainForm.MenuHelp
                         })
                    item.Visible = true;
            }
        }

        /// <summary>Hides the stock view buttons (Data/Plan/Setup/Config/Sim/Help) while the sidebar is in use.</summary>
        public static void HideStockViewButtons(MainV2 mainForm)
        {
            if (sidebar == null || mainForm == null)
                return;
            foreach (var item in new ToolStripItem[]
                     {
                         mainForm.MenuFlightData, mainForm.MenuFlightPlanner, mainForm.MenuInitConfig,
                         mainForm.MenuConfigTune, mainForm.MenuSimulation, mainForm.MenuHelp
                     })
                if (item != null && item.Visible)
                    item.Visible = false;
        }

        /// <summary>Called once the stock start-up screen has been shown: open the AeroAid dashboard.</summary>
        public static void ShowStartScreen(MainSwitcher view)
        {
            if (!AeroSettings.UseSidebar)
                return;
            try
            {
                var target = AeroSettings.StartScreen;
                if (target == "AeroFireDetection") target = ScreenAiDetection; // renamed page
                if (!view.screens.Exists(s => s.Name == target))
                    target = ScreenDashboard;
                main.AeroNavigate(target);
            }
            catch (Exception ex)
            {
                log.Error("Start screen failed - staying on Flight Data", ex);
            }
        }

        /// <summary>Fired when the main window loses focus: all held movement must stop.</summary>
        public static event Action MainFormDeactivated;

        private static void OnMainFormDeactivated()
        {
            try
            {
                MainFormDeactivated?.Invoke();
            }
            catch (Exception ex)
            {
                log.Error("MainFormDeactivated handler failed", ex);
            }
        }

        /// <summary>
        /// Creates the Firebase cloud link (outbound HTTPS only). It connects automatically when a saved station
        /// sign-in exists and auto-connect is enabled; it never commands the aircraft on its own.
        /// </summary>
        private static void InstallCloud(MainV2 mainForm)
        {
            try
            {
                Cloud.CloudSettings.ImportConfigFile();
                var ui = System.Threading.SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
                var cloudLog = new Cloud.CloudLog(System.IO.Path.Combine(Settings.GetUserDataDirectory(), "aeroaid_cloud.log"));
                var mgr = new Cloud.CloudConnectionManager(ui, c => c.Simulation
                    ? (Cloud.IDeliveryVehicle)new Cloud.SimulatedDeliveryVehicle(Cloud.CloudSettings.SimHomeLat, Cloud.CloudSettings.SimHomeLng)
                    : new Cloud.MavlinkDeliveryVehicle(), null, cloudLog);
                mgr.PersistSignIn = (email, token) =>
                {
                    try
                    {
                        Cloud.CloudSettings.Email = email;
                        Cloud.CloudSettings.RefreshToken = token;
                        AeroSettings.Save();
                    }
                    catch (Exception ex)
                    {
                        log.Error("Could not save the cloud sign-in", ex);
                    }
                };
                var lastAwaiting = 0;
                mgr.Updated += () =>
                {
                    var proc = mgr.Processor;
                    if (proc == null) return;
                    var awaiting = proc.AwaitingCount;
                    if (awaiting > lastAwaiting)
                        System.Media.SystemSounds.Exclamation.Play();
                    lastAwaiting = awaiting;
                    var showing = new[] { Cloud.RequestStatus.Validating, Cloud.RequestStatus.AwaitingApproval, Cloud.RequestStatus.Approved,
                        Cloud.RequestStatus.InProgress, Cloud.RequestStatus.Arrived };
                    DeliveryMapMarkers.Set(proc.Requests
                        .Where(r => Array.IndexOf(showing, r.Status) >= 0 && Cloud.Geo.IsValidLatLng(r.Latitude, r.Longitude))
                        .Select(r => new DeliveryDestination
                        {
                            Id = r.Key, Lat = r.Latitude, Lng = r.Longitude, AccuracyM = r.Accuracy, Highlight = r.Key == proc.ActiveId,
                            Label = "Delivery " + r.ShortId + " · " + Cloud.RequestStatus.Label(r.Status)
                        }));
                };
                Cloud.CloudConnectionManager.Instance = mgr;
                mgr.UseSavedSignIn(Cloud.CloudSettings.Email, Cloud.CloudSettings.RefreshToken);
                if (Cloud.CloudSettings.AutoConnect && mgr.HasSignIn)
                    mgr.Connect(Cloud.CloudConfig.FromSettings());
            }
            catch (Exception ex)
            {
                log.Error("Cloud connection could not be initialised - the rest of the Ground Station is unaffected", ex);
            }
        }

        private static Input.ShortcutAction MoveToAction(Flight.MoveDirection d)
        {
            switch (d)
            {
                case Flight.MoveDirection.Forward: return Input.ShortcutAction.Forward;
                case Flight.MoveDirection.Backward: return Input.ShortcutAction.Backward;
                case Flight.MoveDirection.Left: return Input.ShortcutAction.Left;
                case Flight.MoveDirection.Right: return Input.ShortcutAction.Right;
                case Flight.MoveDirection.Up: return Input.ShortcutAction.Up;
                case Flight.MoveDirection.Down: return Input.ShortcutAction.Down;
                case Flight.MoveDirection.YawLeft: return Input.ShortcutAction.YawLeft;
                default: return Input.ShortcutAction.YawRight;
            }
        }

        private static void RegisterScreens(MainSwitcher view)
        {
            view.AddScreen(new MainSwitcher.Screen(ScreenShortcuts, typeof(ShortcutsView), false));
            // persistent screens keep their state (map position, logs) between visits
            view.AddScreen(new MainSwitcher.Screen(ScreenDashboard, typeof(DashboardView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenFlightControl, typeof(FlightControlView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenTelemetry, typeof(TelemetryView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenLiveCamera, typeof(LiveCameraView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenCameraControl, typeof(CameraControlView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenAiDetection, typeof(AiDetectionView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenVoice, typeof(VoiceView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenCloud, typeof(CloudConnectionView), true));
            view.AddScreen(new MainSwitcher.Screen(ScreenSettings, typeof(SettingsView), false));
            view.AddScreen(new MainSwitcher.Screen(ScreenAbout, typeof(AboutView), false));
        }

        private static void BuildNavigation(Sidebar bar, MainSwitcher view)
        {
            bar.AddSection("Operations");
            bar.AddItem(ScreenDashboard, "Dashboard", AeroIcons.Dashboard, () => view.ShowScreen(ScreenDashboard));
            bar.AddItem(ScreenFlightControl, "Flight Control", AeroIcons.FlightControl, () => view.ShowScreen(ScreenFlightControl));
            bar.AddItem("FlightPlanner", "Mission Planner", AeroIcons.Mission, () => main.AeroNavigate("FlightPlanner"));
            bar.AddItem(ScreenLiveCamera, "Live Camera", AeroIcons.Camera, () => view.ShowScreen(ScreenLiveCamera));
            bar.AddItem(ScreenAiDetection, "AI Detection", AeroIcons.AiDetection, () => view.ShowScreen(ScreenAiDetection),
                () => Vision.AiDetectionManager.Instance.UnacknowledgedAlert);
            bar.AddItem(ScreenTelemetry, "Telemetry", AeroIcons.Telemetry, () => view.ShowScreen(ScreenTelemetry));
            bar.AddItem(ScreenCameraControl, "Camera Control", AeroIcons.CameraControl, () => view.ShowScreen(ScreenCameraControl));
            bar.AddItem(ScreenVoice, "Voice & Microphone", AeroIcons.Mic, () => view.ShowScreen(ScreenVoice));
            bar.AddItem(ScreenCloud, "Cloud Connection", AeroIcons.Cloud, () => view.ShowScreen(ScreenCloud),
                () => (Cloud.CloudConnectionManager.Instance?.Processor?.AwaitingCount ?? 0) > 0);

            bar.AddSection("Mission Planner tools");
            bar.AddItem("FlightData", "Flight Data (HUD)", AeroIcons.Hud, () => main.AeroNavigate("FlightData"));
            bar.AddItem("HWConfig", "Vehicle Setup", AeroIcons.Setup, () => main.AeroNavigate("HWConfig"));
            bar.AddItem("SWConfig", "Config / Tuning", AeroIcons.Tuning, () => main.AeroNavigate("SWConfig"));
            bar.AddItem("Simulation", "Simulation (SITL)", AeroIcons.Simulation, () => main.AeroNavigate("Simulation"));
            bar.AddItem("Help", "Help", AeroIcons.Help, () => main.AeroNavigate("Help"));

            bar.AddSection("Application");
            bar.AddItem(ScreenSettings, "Settings", AeroIcons.Settings, () => view.ShowScreen(ScreenSettings));
            bar.AddItem(ScreenShortcuts, "Controls & Shortcuts", AeroIcons.Keyboard, () => view.ShowScreen(ScreenShortcuts));
            bar.AddItem(ScreenAbout, "About Application", AeroIcons.About, () => view.ShowScreen(ScreenAbout));
        }
    }
}
