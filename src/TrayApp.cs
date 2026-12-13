using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Windows.Forms;

namespace ArrowOverlay
{
    // Owns the tray icon, the global hotkeys and the overlay, and runs the line-placing state machine:
    //   point 1 key   -> (Tab) a 50% dot follows the mouse
    //   point 1 again -> lock the dot in as point 1, preview a 50% line to the cursor
    //   right click   -> lock point 1, or set point 2 to fix the line at full opacity
    //   delete key    -> (Backspace) delete the line
    //   menu key      -> (M) open the tray menu at the mouse
    //
    // Hotkeys are ignored while Alt, Ctrl or Windows is held, so shortcuts like Alt+Tab still work.
    //
    // Once a line is started, a right click does the same as the key for the current step, and is
    // kept from the game. Left clicks always go to the game.
    //
    // With "Anchor to base" on, the line stays on the same spot of the base while the game is
    // panned or zoomed: from point 1 on, ViewTracker follows the view by watching the screen, and
    // the line's points are kept as they were on screen when it started.
    //
    // Everything is drawn on one monitor (chosen in the tray menu), and the hotkeys only work while
    // the mouse is on it, so on other monitors they type as normal.
    //
    // The hotkeys (and right clicks) also only work while Clash of Clans has focus, so in every
    // other window they type and click as normal.
    internal sealed class TrayApp : ApplicationContext
    {
        private enum Mode { None, Aiming, Placing, Placed }

        private sealed class KeyState
        {
            public bool Down;
            public int LastTick;
        }

        // Set while right clicks place points, on this monitor. The mouse hook runs on its own
        // thread, so this is never changed in place, only replaced whole.
        private sealed class ClickCapture
        {
            public readonly Rectangle Monitor;

            public ClickCapture(Rectangle monitor)
            {
                Monitor = monitor;
            }
        }

        private static readonly uint OwnProcessId = (uint)Process.GetCurrentProcess().Id;

        // Google Play Games runs the game in its emulator, crosvm.exe, in a window named after it.
        private const string GameTitle = "Clash of Clans";
        private const string EmulatorProcess = "crosvm";

        private const byte PreviewOpacity = 128; // 50%
        private const byte FullOpacity = 255;

        // A held key repeats at least once a second, so a "still down" key that has been quiet
        // for longer than this lost its key-up somewhere (e.g. to an elevated window).
        private const int StaleKeyMs = 1500;

        // Line thickness options in the tray menu, in pixels at 100% display scaling.
        private static readonly float[] ThicknessChoices = { 1f, 2f, 3f, 4f, 5f, 6f, 8f, 10f };

        private readonly Settings settings;
        private readonly OverlayWindow overlay;
        private readonly KeyboardHook hook;
        private readonly MouseHook mouseHook;
        private readonly System.Threading.SynchronizationContext uiThread;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem anchorItem;
        private readonly Timer previewTimer;
        private readonly Timer topmostTimer;
        private readonly KeyState point1Key = new KeyState();
        private readonly KeyState deleteKey = new KeyState();
        private readonly KeyState menuKey = new KeyState();

        private Mode mode = Mode.None;
        private PointF point1; // the line's points as they were on screen when tracking started
        private PointF point2;
        private ViewMove view = ViewMove.None; // how the game's view has moved since then
        private ViewTracker tracker; // null while the view isn't followed
        private Rectangle gameArea; // the game's part of the screen, when point 1 was placed
        private Point lastCursor;
        private MonitorMetrics metrics;
        private bool dialogOpen;
        private Icon trayImage;
        private volatile ClickCapture clickCapture; // null when no clicks are taken
        private volatile bool menuOpen;
        private IntPtr focusBeforeMenu; // the window to give focus back to after the menu hotkey

        public TrayApp()
        {
            settings = Settings.Load();
            overlay = new OverlayWindow();

            previewTimer = new Timer { Interval = 10 };
            previewTimer.Tick += delegate { UpdatePreview(false); };

            topmostTimer = new Timer { Interval = 2000 };
            topmostTimer.Tick += delegate { overlay.KeepOnTop(); };
            topmostTimer.Start();

            menu = new ContextMenuStrip();
            anchorItem = new ToolStripMenuItem("Anchor to base", null, delegate { ToggleAnchor(); });
            menu.Items.Add(anchorItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Hotkeys...", null, delegate { ShowHotkeyDialog(); });
            menu.Items.Add("Colour...", null, delegate { ShowColourDialog(); });
            menu.Items.Add(CreateThicknessMenu());
            menu.Items.Add(CreateMonitorMenu());
            menu.Items.Add("Delete line", null, delegate { ClearLine(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { ExitThread(); });
            menu.Opening += delegate
            {
                foreach (ToolStripItem item in menu.Items)
                    item.Enabled = !dialogOpen || item.Text == "Exit";
                anchorItem.Checked = settings.AnchorToBase;
            };
            menu.Opened += delegate { menuOpen = true; };
            menu.Closed += delegate
            {
                menuOpen = false;
                if (focusBeforeMenu == IntPtr.Zero)
                    return;
                // Once any clicked item has run, hand focus back to the game, unless it opened a dialog.
                IntPtr window = focusBeforeMenu;
                focusBeforeMenu = IntPtr.Zero;
                uiThread.Post(delegate
                {
                    if (!dialogOpen)
                        NativeMethods.SetForegroundWindow(window);
                }, null);
            };

            tray = new NotifyIcon { ContextMenuStrip = menu };
            UpdateTrayIcon();
            UpdateTrayText();
            tray.Visible = true;

            hook = new KeyboardHook(OnKey);

            // Creating the menu installed the UI thread's context, which clicks are passed back through.
            uiThread = System.Threading.SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            mouseHook = new MouseHook(OnMousePress);

            tray.ShowBalloonTip(4000, "Arrow Overlay is running",
                string.Format("Press {0} to start a line, then right-click to place each point. {1} deletes it, {2} opens the menu.",
                    KeyNames.Get(settings.Point1Key), KeyNames.Get(settings.DeleteKey), KeyNames.Get(settings.MenuKey)),
                ToolTipIcon.Info);
        }

        // Called from the keyboard hook for every key event. Returns true to swallow the key.
        private bool OnKey(int vk, bool down)
        {
            if (down && dialogOpen)
                return false; // let keys reach the open dialog

            KeyState hotkey = vk == settings.Point1Key ? point1Key
                : vk == settings.MenuKey ? menuKey
                : null;
            if (hotkey != null)
                return OnHotkey(hotkey, down);

            if (vk == settings.DeleteKey)
                return OnDeleteKey(down);

            if (menuOpen && vk == (int)Keys.Escape)
            {
                if (down)
                    menu.Close();
                return true;
            }
            return false;
        }

        // Hotkeys act once per press (auto-repeat is ignored), and only while the game has focus and
        // the mouse is on the overlay's monitor. Elsewhere they're left alone so they type as normal.
        private bool OnHotkey(KeyState state, bool down)
        {
            if (!down)
            {
                bool swallowedDown = state.Down;
                state.Down = false;
                return swallowedDown;
            }

            int now = Environment.TickCount;
            if (IsHeld(state, now))
            {
                state.LastTick = now;
                return true; // auto-repeat
            }
            if (ModifierHeld() || !OverlayScreen.Bounds.Contains(Cursor.Position) || !GameFocused())
                return false;
            state.Down = true;
            state.LastTick = now;

            if (state == menuKey)
                ToggleMenu();
            else if (mode == Mode.Aiming)
                LockPoint1(Cursor.Position);
            else
                StartAiming();
            return true;
        }

        private static bool ModifierHeld()
        {
            foreach (Keys key in new[] { Keys.Menu, Keys.ControlKey, Keys.LWin, Keys.RWin })
            {
                if ((NativeMethods.GetAsyncKeyState((int)key) & 0x8000) != 0)
                    return true;
            }
            return false;
        }

        // True while the game is the focused window, or this app's own menu is (so the menu key can
        // close the menu it opened over the game).
        private static bool GameFocused()
        {
            IntPtr window = NativeMethods.GetForegroundWindow();
            if (window == IntPtr.Zero)
                return false;

            uint processId;
            NativeMethods.GetWindowThreadProcessId(window, out processId);
            if (processId == OwnProcessId)
                return true;

            var text = new StringBuilder(256);
            NativeMethods.GetWindowText(window, text, text.Capacity);
            string title = text.ToString().Trim();
            if (string.Equals(title, GameTitle, StringComparison.OrdinalIgnoreCase))
                return true;
            // Extra text around the name is only allowed in the emulator, so a browser tab or a video
            // about the game doesn't count.
            return title.IndexOf(GameTitle, StringComparison.OrdinalIgnoreCase) >= 0 && IsEmulator(processId);
        }

        private static bool IsEmulator(uint processId)
        {
            try
            {
                using (Process process = Process.GetProcessById((int)processId))
                    return string.Equals(process.ProcessName, EmulatorProcess, StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                return false; // it has exited
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        // Unlike the other hotkeys, the delete key (Backspace by default) is only taken while there's
        // something to delete, the game has focus and the mouse is on the overlay's monitor, so it
        // still works as Backspace everywhere else.
        private bool OnDeleteKey(bool down)
        {
            if (!down)
            {
                bool swallowedDown = deleteKey.Down;
                deleteKey.Down = false;
                return swallowedDown;
            }

            int now = Environment.TickCount;
            if (IsHeld(deleteKey, now))
            {
                deleteKey.LastTick = now;
                return true; // auto-repeat of a press that deleted something
            }
            if (mode == Mode.None || ModifierHeld() || !OverlayScreen.Bounds.Contains(Cursor.Position) || !GameFocused())
                return false;
            deleteKey.Down = true;
            deleteKey.LastTick = now;
            ClearLine();
            return true;
        }

        // Opens the tray menu at the mouse, so it can be reached from a fullscreen game.
        private void ToggleMenu()
        {
            if (menu.Visible)
            {
                menu.Close();
                return;
            }
            focusBeforeMenu = NativeMethods.GetForegroundWindow();
            menu.Show(Cursor.Position);
            // As the tray icon does, so a click anywhere else closes the menu.
            NativeMethods.SetForegroundWindow(menu.Handle);
        }

        // Runs on the mouse hook's thread: decides from clickCapture alone whether to take the
        // click, and hands the work to the UI thread. Returns true to keep the click from the game.
        private bool OnMousePress(MouseButtons button, Point point)
        {
            // Backup for when the menu couldn't take focus: a click elsewhere still closes it.
            if (menuOpen && !IsShellOrOwnWindow(point))
                uiThread.Post(delegate { menu.Close(); }, null);

            ClickCapture capture = clickCapture;
            if (button != MouseButtons.Right || capture == null || !capture.Monitor.Contains(point)
                || IsShellOrOwnWindow(point) || !GameFocused())
                return false;
            uiThread.Post(delegate { OnPlaceClick(point); }, null);
            return true;
        }

        // The taskbar, its tray and this app's own menus and dialogs always get their clicks,
        // so the tray icon can still be right-clicked while a line is up.
        private static bool IsShellOrOwnWindow(Point point)
        {
            IntPtr window = NativeMethods.GetAncestor(
                NativeMethods.WindowFromPoint(new NativeMethods.POINT(point.X, point.Y)), NativeMethods.GA_ROOT);
            if (window == IntPtr.Zero)
                return false;

            uint processId;
            NativeMethods.GetWindowThreadProcessId(window, out processId);
            if (processId == OwnProcessId)
                return true;

            var className = new StringBuilder(64);
            NativeMethods.GetClassName(window, className, className.Capacity);
            string name = className.ToString();
            return name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd" || name == "NotifyIconOverflowWindow";
        }

        // A right click places the next point at the click.
        private void OnPlaceClick(Point point)
        {
            if (mode == Mode.Aiming)
                LockPoint1(point);
            else if (mode == Mode.Placing)
                SetPoint2(point);
        }

        private static bool IsHeld(KeyState state, int now)
        {
            return state.Down && unchecked(now - state.LastTick) < StaleKeyMs;
        }

        // First press of the point 1 key: a 50% dot follows the mouse.
        private void StartAiming()
        {
            StopTracking();
            metrics = MonitorMetrics.For(OverlayScreen);
            SetMode(Mode.Aiming);
            UpdatePreview(true);
            previewTimer.Start();
        }

        // Second press (or a click): the dot becomes point 1 and the line preview starts. The game
        // has focus, so its window says which part of the screen to watch.
        private void LockPoint1(Point at)
        {
            point1 = at;
            view = ViewMove.None;
            gameArea = GameArea(NativeMethods.GetForegroundWindow(), metrics.Bounds);
            SetMode(Mode.Placing);
            StartTracking();
            UpdatePreview(true);
        }

        // Point 2 fixes the line.
        private void SetPoint2(Point at)
        {
            point2 = view.Unmap(at);
            previewTimer.Stop();
            SetMode(Mode.Placed);
            Redraw();
        }

        private void ClearLine()
        {
            previewTimer.Stop();
            StopTracking();
            SetMode(Mode.None);
            overlay.Hide();
        }

        private void SetMode(Mode newMode)
        {
            mode = newMode;
            bool placing = mode == Mode.Aiming || mode == Mode.Placing;
            clickCapture = placing ? new ClickCapture(OverlayScreen.Bounds) : null;
        }

        private void UpdatePreview(bool force)
        {
            Point cursor = Cursor.Position;
            if (!force && cursor == lastCursor)
                return;
            lastCursor = cursor;
            if (mode == Mode.Placing)
                DrawLine(cursor, PreviewOpacity);
            else
                Scenes.Dot(overlay, metrics.Bounds, cursor, settings.Colour, LineWidth, PreviewOpacity);
        }

        private void Redraw()
        {
            if (mode == Mode.Placed)
                DrawLine(view.Map(point2), FullOpacity);
            else if (mode == Mode.Aiming || mode == Mode.Placing)
                UpdatePreview(true);
        }

        // Draws the line from point 1 through towards (on screen): the cursor while placing point 2,
        // then point 2.
        private void DrawLine(PointF towards, byte opacity)
        {
            PointF from = view.Map(point1);
            Scenes.Line(overlay, metrics.Bounds, from, towards, settings.Colour, LineWidth, opacity);
            if (tracker != null)
                tracker.Drawn(from, towards, LineWidth * 2 + 4); // covers the dot drawn when they coincide
        }

        private float LineWidth
        {
            get { return settings.LineThickness * metrics.Scale; }
        }

        // Turned on with a line up, the line is anchored where it is now; turned off, it stays put on screen.
        private void ToggleAnchor()
        {
            settings.AnchorToBase = !settings.AnchorToBase;
            settings.Save();
            if (mode != Mode.Placing && mode != Mode.Placed)
                return;
            point1 = view.Map(point1);
            point2 = view.Map(point2);
            view = ViewMove.None;
            StopTracking();
            StartTracking();
        }

        private void StartTracking()
        {
            if (!settings.AnchorToBase)
                return;
            tracker = new ViewTracker(gameArea);
            Redraw(); // tells the tracker where the line is
            tracker.Start((sender, move) => uiThread.Post(delegate
            {
                if (sender != tracker)
                    return; // from a tracker that has since been stopped
                view = move;
                Redraw();
            }, null));
        }

        private void StopTracking()
        {
            if (tracker == null)
                return;
            tracker.Dispose();
            tracker = null;
        }

        // The game window's client area on monitor, so a windowed game's still surroundings aren't
        // watched. The whole monitor if the window doesn't cover a good part of it.
        private static Rectangle GameArea(IntPtr window, Rectangle monitor)
        {
            NativeMethods.RECT client;
            var origin = new NativeMethods.POINT(0, 0);
            if (NativeMethods.GetClientRect(window, out client) && NativeMethods.ClientToScreen(window, ref origin))
            {
                var area = new Rectangle(origin.X, origin.Y, client.Right, client.Bottom);
                area.Intersect(monitor);
                if (area.Width >= monitor.Width / 4 && area.Height >= monitor.Height / 4)
                    return area;
            }
            return monitor;
        }

        // The monitor chosen in the tray menu, or the main one.
        private Screen OverlayScreen
        {
            get
            {
                foreach (Screen screen in Screen.AllScreens)
                {
                    if (screen.DeviceName == settings.Monitor)
                        return screen;
                }
                return Screen.PrimaryScreen;
            }
        }

        private ToolStripMenuItem CreateMonitorMenu()
        {
            var monitorMenu = new ToolStripMenuItem("Monitor");
            monitorMenu.DropDownItems.Add(new ToolStripMenuItem()); // replaced when opened
            monitorMenu.DropDownOpening += delegate
            {
                monitorMenu.DropDownItems.Clear();
                string current = OverlayScreen.DeviceName;
                foreach (Screen screen in Screen.AllScreens)
                {
                    var item = new ToolStripMenuItem(MonitorName(screen), null, delegate { SetMonitor(screen); });
                    item.Checked = screen.DeviceName == current;
                    monitorMenu.DropDownItems.Add(item);
                }
            };
            return monitorMenu;
        }

        // e.g. "Display 2 - 1920x1080 (main)"
        private static string MonitorName(Screen screen)
        {
            string device = screen.DeviceName;
            int at = device.IndexOf("DISPLAY", StringComparison.OrdinalIgnoreCase);
            string number = at >= 0 ? device.Substring(at + "DISPLAY".Length) : device;
            return string.Format("Display {0} - {1}x{2}{3}",
                number, screen.Bounds.Width, screen.Bounds.Height, screen.Primary ? " (main)" : "");
        }

        private void SetMonitor(Screen screen)
        {
            settings.Monitor = screen.DeviceName;
            settings.Save();
            ClearLine();
        }


        private void ShowHotkeyDialog()
        {
            dialogOpen = true;
            try
            {
                using (var form = new HotkeyForm(Settings.HotkeyLabels, settings.Hotkeys, Settings.DefaultHotkeys))
                {
                    if (form.ShowDialog() != DialogResult.OK)
                        return;
                    settings.Hotkeys = form.ChosenKeys;
                    settings.Save();
                    UpdateTrayText();
                }
            }
            finally
            {
                dialogOpen = false;
            }
        }

        private void ShowColourDialog()
        {
            dialogOpen = true;
            try
            {
                using (var dialog = new ColorDialog { Color = settings.Colour, FullOpen = true, AnyColor = true })
                {
                    if (dialog.ShowDialog() != DialogResult.OK)
                        return;
                    settings.Colour = dialog.Color;
                    settings.Save();
                    UpdateTrayIcon();
                    Redraw();
                }
            }
            finally
            {
                dialogOpen = false;
            }
        }

        private ToolStripMenuItem CreateThicknessMenu()
        {
            var thickness = new ToolStripMenuItem("Thickness");
            foreach (float px in ThicknessChoices)
            {
                var item = new ToolStripMenuItem(px + " px", null, delegate { SetThickness(px); });
                item.Tag = px;
                thickness.DropDownItems.Add(item);
            }
            thickness.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem item in thickness.DropDownItems)
                    item.Checked = (float)item.Tag == settings.LineThickness;
            };
            return thickness;
        }

        private void SetThickness(float px)
        {
            settings.LineThickness = px;
            settings.Save();
            Redraw();
        }

        private void UpdateTrayText()
        {
            string text = string.Format("Arrow Overlay\n{0} = start line, {1} = delete, {2} = menu",
                KeyNames.Get(settings.Point1Key), KeyNames.Get(settings.DeleteKey), KeyNames.Get(settings.MenuKey));
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text; // NotifyIcon's limit
        }

        // Draws the tray icon in the current colour: a diagonal line running off both corners.
        private void UpdateTrayIcon()
        {
            int size = SystemInformation.SmallIconSize.Width;
            using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var line = new Pen(settings.Colour, Math.Max(2f, size / 8f)))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawLine(line, 0, size, size, 0);
                }

                IntPtr handle = bmp.GetHicon();
                Icon icon;
                using (Icon temp = Icon.FromHandle(handle))
                    icon = (Icon)temp.Clone(); // the clone owns a copy of the handle
                NativeMethods.DestroyIcon(handle);

                tray.Icon = icon;
                if (trayImage != null)
                    trayImage.Dispose();
                trayImage = icon;
            }
        }

        protected override void ExitThreadCore()
        {
            previewTimer.Stop();
            topmostTimer.Stop();
            StopTracking();
            hook.Dispose();
            mouseHook.Dispose();
            overlay.Dispose();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            if (trayImage != null)
                trayImage.Dispose();
            base.ExitThreadCore();
        }
    }
}
