using System.Text.Json;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>Carries out one computer-toolset call on the real desktop.</summary>
internal sealed class ComputerExecutor
{
    private readonly BotConfig _config;

    public ComputerExecutor(BotConfig config) => _config = config;

    /// <summary>The last screenshot sent to the model; all coordinates refer to it.</summary>
    public Shot? LastShot { get; private set; }

    /// <summary>When the last full screenshot was taken (UTC).</summary>
    public DateTime LastShotUtc { get; private set; } = DateTime.MinValue;

    /// <summary>The screen the agent is looking at (index into ScreenCapture.Screens(); 0 = main screen).</summary>
    public int ActiveScreen { get; private set; }

    public Shot TakeScreenshot()
    {
        var takenAt = DateTime.UtcNow;
        var count = ScreenCapture.Screens().Count;
        if (ActiveScreen >= count || !_config.UseAllScreens) ActiveScreen = 0; // screen unplugged, or main screen only
        var bounds = ScreenCapture.Screens()[ActiveScreen];
        var scan = FindMarks(bounds);
        LastShot = ScreenCapture.CaptureRect(bounds, _config.ScreenshotMaxLongEdge, AgentPoint, drawUserCursor: !_config.ShareWithUser, scan.Marks);
        LastMarks = scan.Marks;
        LastOutOfView = scan.OutOfView;
        LastShotUtc = takenAt;
        return LastShot;
    }

    /// <summary>The clickable elements numbered on the last screenshot (empty when none, or when numbering is off).</summary>
    public IReadOnlyList<ElementMark> LastMarks { get; private set; } = [];

    /// <summary>The element list for the model, to send along with the last screenshot ("" when there are none).</summary>
    public string MarksNote => ElementMap.Describe(LastMarks, LastOutOfView);

    /// <summary>Clickable elements that exist on the last screenshot's windows but are scrolled out of view.</summary>
    public int LastOutOfView { get; private set; }

    private ElementScan FindMarks(System.Drawing.Rectangle area) =>
        _config.ElementMarks ? ElementMap.Find(area, _config.BlockedProcesses) : ElementScan.Empty;

    /// <summary>
    /// Screenshot of only the window in front (cut to the screen it is on): fewer pixels, so cheaper and
    /// sharper. Coordinates refer to this image until the next screenshot. Falls back to the whole screen
    /// when there is no usable window.
    /// </summary>
    public Shot TakeWindowScreenshot(IntPtr window)
    {
        if (window == IntPtr.Zero || !Native.GetWindowRect(window, out var r)) return TakeScreenshot();
        var rect = System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        var screens = ScreenCapture.Screens();
        var center = new System.Drawing.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        var index = Enumerable.Range(0, screens.Count).FirstOrDefault(i => screens[i].Contains(center));
        if (!_config.UseAllScreens && index != 0) return TakeScreenshot();
        var visible = System.Drawing.Rectangle.Intersect(rect, screens[index]);
        if (visible.Width < 200 || visible.Height < 150) return TakeScreenshot(); // minimized or tiny

        var takenAt = DateTime.UtcNow;
        ActiveScreen = index;
        var scan = FindMarks(visible);
        LastShot = ScreenCapture.CaptureRect(visible, _config.ScreenshotMaxLongEdge, AgentPoint, drawUserCursor: !_config.ShareWithUser, scan.Marks)
                   with { IsWindow = true };
        LastMarks = scan.Marks;
        LastOutOfView = scan.OutOfView;
        LastShotUtc = takenAt;
        return LastShot;
    }

    /// <summary>Switches to another screen (1-based number) and returns its screenshot.</summary>
    public Shot SwitchScreen(int number)
    {
        if (!_config.UseAllScreens) throw new InvalidOperationException("The user only allows the main screen.");
        var count = ScreenCapture.Screens().Count;
        if (number < 1 || number > count)
            throw new ArgumentException($"There is no screen {number}. Available: 1 to {count}.");
        ActiveScreen = number - 1;
        return TakeScreenshot();
    }

    /// <summary>A human-readable description, used for approval dialogs and the log.</summary>
    public static string Describe(ToolCall call)
    {
        var i = call.Input;
        string Coord(string key = "coordinate") =>
            i.TryGetValue(key, out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() == 2
                ? $"({c[0].GetDouble():0},{c[1].GetDouble():0})" : "current position";
        string Str(string key) => i.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string Mods() => Str("text") is { Length: > 0 } m ? $" holding {m}" : "";
        // "on [12] button \"Save\"" when the model (or click_element) said what it means to hit.
        string On() => Str("target") is { Length: > 0 } t ? $" on {t}" : "";

        return call.Name switch
        {
            "screenshot" => "Take a screenshot",
            "zoom" => "Zoom in on a region",
            "left_click" => $"Left-click{On()} at {Coord()}{Mods()}",
            "right_click" => $"Right-click{On()} at {Coord()}{Mods()}",
            "middle_click" => $"Middle-click at {Coord()}{Mods()}",
            "double_click" => $"Double-click{On()} at {Coord()}{Mods()}",
            "triple_click" => $"Triple-click at {Coord()}{Mods()}",
            "left_click_drag" => $"Drag from {Coord("start_coordinate")} to {Coord()}{Mods()}",
            "mouse_move" => $"Move mouse to {Coord()}",
            "left_mouse_down" => "Press left mouse button",
            "left_mouse_up" => "Release left mouse button",
            "cursor_position" => "Read mouse position",
            "scroll" => $"Scroll {Str("scroll_direction")} {(i.TryGetValue("scroll_amount", out var a) ? a.ToString() : "")}x at {Coord()}{Mods()}",
            "type" => $"Type text: \"{Truncate(Str("text"), 200)}\"",
            "key" => $"Press key {Str("text")}{(i.TryGetValue("repeat", out var r) ? $" x{r}" : "")}",
            "hold_key" => $"Hold key {Str("text")} for {(i.TryGetValue("duration", out var d) ? d.ToString() : "?")}s",
            "wait" => $"Wait {(i.TryGetValue("duration", out var w) ? w.ToString() : "?")}s",
            _ => $"{call.Name} {JsonSerializer.Serialize(i)}",
        };
    }

    /// <summary>Executes the call. Returns text and/or an image for the tool result.</summary>
    public (string? Text, byte[]? Png) Execute(ToolCall call, CancellationToken ct)
    {
        var i = call.Input;
        NeedsPointerCloseup = false; // only the action that sets it gets a close-up
        switch (call.Name)
        {
            case "screenshot":
                return (null, TakeScreenshot().Png);

            case "zoom":
            {
                var shot = LastShot ?? TakeScreenshot();
                var region = i["region"];
                var png = ScreenCapture.Zoom(shot, region[0].GetDouble(), region[1].GetDouble(),
                                             region[2].GetDouble(), region[3].GetDouble(), _config.ScreenshotMaxLongEdge, AgentPoint);
                return (null, png);
            }

            case "left_click":
            case "right_click":
            case "middle_click":
            case "double_click":
            case "triple_click":
            {
                string? snapNote = null;
                NeedsPointerCloseup = false;
                if (i.TryGetValue("coordinate", out var c) && c.ValueKind == JsonValueKind.Array)
                {
                    var (x, y) = Map(c);
                    // A click just beside a button / link / checkbox is moved onto it (not for triple-click text selection).
                    if (_config.SnapClicks && call.Name != "triple_click" && !i.ContainsKey("_exact") && LastShot is { } shot)
                        (x, y, snapNote) = ClickSnapper.Snap(x, y, shot);
                    // No UI element known at the point (a game, a canvas): show the model a close-up of where it clicked.
                    NeedsPointerCloseup = snapNote is null && !ClickSnapper.HasClickableAt(x, y);
                    MovePointer(x, y);
                }
                var button = call.Name switch
                {
                    "right_click" => MouseButton.Right,
                    "middle_click" => MouseButton.Middle,
                    _ => MouseButton.Left,
                };
                var count = call.Name switch { "double_click" => 2, "triple_click" => 3, _ => 1 };
                InputController.Click(button, count, InputController.ParseModifiers(OptString(i, "text")));
                return (snapNote is null ? PointerNote() : PointerNote() + " " + snapNote, null);
            }

            case "left_click_drag":
            {
                var (x0, y0) = Map(i["start_coordinate"]);
                var (x1, y1) = Map(i["coordinate"]);
                MovePointer(x0, y0);
                InputController.Drag(x0, y0, x1, y1, InputController.ParseModifiers(OptString(i, "text")));
                AgentPoint = new System.Drawing.Point(x1, y1);
                return (PointerNote(), null);
            }

            case "mouse_move":
            {
                var (x, y) = Map(i["coordinate"]);
                MovePointer(x, y);
                NeedsPointerCloseup = true; // hovering: the exact spot matters (tooltips, mouse-overs)
                return (PointerNote(), null);
            }

            case "left_mouse_down":
                InputController.MouseDown(MouseButton.Left);
                return ("OK", null);

            case "left_mouse_up":
                InputController.MouseUp(MouseButton.Left);
                return ("OK", null);

            case "cursor_position":
            {
                var shot = LastShot ?? TakeScreenshot();
                // While sharing, the real pointer is the user's; report the agent's own pointer instead.
                var (sx, sy) = _config.ShareWithUser && AgentPoint is { } own ? (own.X, own.Y) : InputController.CursorPosition();
                var x = (int)Math.Round((sx - shot.ScreenBounds.Left) * shot.Scale);
                var y = (int)Math.Round((sy - shot.ScreenBounds.Top) * shot.Scale);
                return ($"X={x}, Y={y}", null);
            }

            case "scroll":
            {
                MoveIfGiven(i);
                var amount = i.TryGetValue("scroll_amount", out var a) ? (int)Math.Round(a.GetDouble()) : 3;
                InputController.Scroll(i["scroll_direction"].GetString() ?? "down", amount,
                                       InputController.ParseModifiers(OptString(i, "text")));
                return ("OK", null);
            }

            case "type":
                InputController.TypeText(i["text"].GetString() ?? "", ct);
                return ("OK", null);

            case "key":
            {
                var repeat = i.TryGetValue("repeat", out var r) ? (int)Math.Round(r.GetDouble()) : 1;
                InputController.PressCombo(i["text"].GetString() ?? "", repeat, ct);
                return ("OK", null);
            }

            case "hold_key":
                InputController.HoldCombo(i["text"].GetString() ?? "", i["duration"].GetDouble(), ct);
                return ("OK", null);

            case "wait":
            {
                var seconds = Math.Clamp(i.TryGetValue("duration", out var d) ? d.GetDouble() : 1, 0, 300);
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
                ct.ThrowIfCancellationRequested();
                return ("OK", null);
            }

            default:
                throw new InvalidOperationException($"Unknown computer action '{call.Name}'.");
        }
    }

    private void MoveIfGiven(IReadOnlyDictionary<string, JsonElement> i)
    {
        if (i.TryGetValue("coordinate", out var c) && c.ValueKind == JsonValueKind.Array)
        {
            var (x, y) = Map(c);
            MovePointer(x, y);
        }
    }

    private (int X, int Y) Map(JsonElement coordinate)
    {
        var shot = LastShot ?? throw new InvalidOperationException("Take a screenshot first; coordinates refer to the last screenshot.");
        return shot.ToScreen(coordinate[0].GetDouble(), coordinate[1].GetDouble());
    }

    /// <summary>
    /// Moves the real pointer to a point. When the computer is not shared with the user, it glides there
    /// in 200 ms (together with the AI pointer) so the user can follow it; when shared, the user's pointer
    /// only jumps briefly for the click and is given back right after.
    /// </summary>
    private void MovePointer(int x, int y)
    {
        if (_config.ShareWithUser) InputController.MoveTo(x, y);
        else InputController.GlideTo(x, y, TimeSpan.FromMilliseconds(200));
        AgentPoint = new System.Drawing.Point(x, y);
    }

    /// <summary>
    /// Set by the last mouse action when the model should see a close-up of its pointer: after hovering, and after
    /// clicks where no UI element is known (games, canvases), since there only the image tells whether it hit.
    /// </summary>
    public bool NeedsPointerCloseup { get; private set; }

    /// <summary>Moves (never clicks) the mouse to a real screen point, e.g. to where typed text will appear.</summary>
    public void PointAt(int x, int y) => MovePointer(x, y);

    /// <summary>
    /// Where the agent's last mouse action went (real screen pixels). Drawn into every screenshot as a magenta
    /// crosshair, so the model sees its own pointer even when the user's pointer was put back elsewhere.
    /// </summary>
    public System.Drawing.Point? AgentPoint { get; private set; }

    /// <summary>The result text of a mouse action: where the agent's pointer is now, in screenshot pixels.</summary>
    private string PointerNote()
    {
        if (AgentPoint is not { } p || LastShot?.FromScreen(p.X, p.Y) is not { } s) return "OK";
        return $"OK. Your pointer (the magenta crosshair in screenshots) is now at ({s.X},{s.Y}).";
    }

    /// <summary>The [x, y] target of an action in screenshot pixels, if it has one.</summary>
    public static (double X, double Y)? Target(ToolCall call) =>
        call.Input.TryGetValue("coordinate", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() == 2
            ? (c[0].GetDouble(), c[1].GetDouble())
            : null;

    private static string? OptString(IReadOnlyDictionary<string, JsonElement> i, string key) =>
        i.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
