using System.Text.Json;

namespace DeskBot.Agent;

/// <summary>
/// The computer actions as ordinary function tools, for models without Anthropic's built-in
/// computer toolset (OpenRouter models, Codex and Claude Code via MCP). Names and fields match
/// the computer toolset, so <see cref="ComputerExecutor"/> handles both.
/// </summary>
internal static class GenericTools
{
    private static JsonElement Coord(string description) => JsonSerializer.SerializeToElement(new
    {
        type = "array",
        items = new { type = "integer" },
        minItems = 2,
        maxItems = 2,
        description,
    });

    private static JsonElement Str(string description) => JsonSerializer.SerializeToElement(new { type = "string", description });
    private static JsonElement Num(string description) => JsonSerializer.SerializeToElement(new { type = "number", description });

    /// <summary>What the model means to hit: DeskBot checks it against what is really under the point before clicking.</summary>
    private static readonly JsonElement Target =
        Str("What you intend to click, in a few words, e.g. 'Save button' or 'search field'. DeskBot checks it against what " +
            "is really under the point and refuses a click that would hit something else.");

    private static readonly JsonElement Modifiers =
        Str("Optional modifier keys held during the action: 'shift', 'ctrl', 'alt', 'super' or a combination like 'ctrl+shift'.");

    private static CustomTool Tool(string name, string description, string[] required, params (string Key, JsonElement Schema)[] props) =>
        new(name, description, props.ToDictionary(p => p.Key, p => p.Schema), required);

    public static IReadOnlyList<CustomTool> Computer { get; } =
    [
        Tool("screenshot", "Take a screenshot of the screen. Do this first, and after actions to check the result.", []),
        Tool("zoom", "Get a sharp close-up of a region of the last screenshot, to read small text or to aim precisely at a small target. " +
            "The close-up has a grid whose labels are full-screenshot coordinates: read the exact coordinates of your target from the labels.",
            ["region"],
            ("region", JsonSerializer.SerializeToElement(new
            {
                type = "array", items = new { type = "integer" }, minItems = 4, maxItems = 4,
                description = "[x0, y0, x1, y1]: top-left and bottom-right corner in screenshot pixels.",
            }))),
        Tool("left_click", "Left-click at a point (screenshot pixels). For a NUMBERED element use click_element instead: it is exact.",
            ["coordinate", "target"],
            ("coordinate", Coord("[x, y] in screenshot pixels, origin top left.")), ("target", Target), ("text", Modifiers)),
        Tool("right_click", "Right-click at a point (screenshot pixels). For a numbered element use click_element.", ["coordinate", "target"],
            ("coordinate", Coord("[x, y] in screenshot pixels.")), ("target", Target), ("text", Modifiers)),
        Tool("double_click", "Double-click at a point (screenshot pixels). For a numbered element use click_element.", ["coordinate", "target"],
            ("coordinate", Coord("[x, y] in screenshot pixels.")), ("target", Target), ("text", Modifiers)),
        Tool("triple_click", "Triple-click at a point, e.g. to select a whole line.", ["coordinate"],
            ("coordinate", Coord("[x, y] in screenshot pixels.")), ("target", Target), ("text", Modifiers)),
        Tool("left_click_drag", "Press the left button at start_coordinate, drag to coordinate and release.",
            ["start_coordinate", "coordinate"],
            ("start_coordinate", Coord("[x, y] where the drag starts.")), ("coordinate", Coord("[x, y] where the drag ends.")),
            ("text", Modifiers)),
        Tool("mouse_move", "Move the mouse pointer without clicking (e.g. to show a tooltip or menu).", ["coordinate"],
            ("coordinate", Coord("[x, y] in screenshot pixels."))),
        Tool("scroll", "Scroll with the mouse wheel at a point.", ["scroll_direction", "scroll_amount"],
            ("coordinate", Coord("[x, y] where to scroll; default is the current pointer position.")),
            ("scroll_direction", JsonSerializer.SerializeToElement(new
            {
                type = "string", @enum = new[] { "up", "down", "left", "right" }, description = "Scroll direction.",
            })),
            ("scroll_amount", JsonSerializer.SerializeToElement(new { type = "integer", description = "Number of wheel clicks, e.g. 3." })),
            ("text", Modifiers)),
        Tool("type", "Type text at the current keyboard focus. Use \\n for Enter.", ["text"],
            ("text", Str("The text to type."))),
        Tool("key", "Press a key or key combination, e.g. 'Return', 'Escape', 'Tab', 'ctrl+s', 'alt+Tab', 'super' (Windows key), 'super+r', 'Page_Down', 'F5'.",
            ["text"],
            ("text", Str("Key name or '+'-joined combination.")),
            ("repeat", JsonSerializer.SerializeToElement(new { type = "integer", description = "How many times to press it (1-100). Default 1." }))),
        Tool("wait", "Wait a number of seconds, e.g. while something loads.", ["duration"],
            ("duration", Num("Seconds to wait (max 300)."))),
        Tool("cursor_position", "Get the current mouse pointer position in screenshot pixels.", []),
    ];

    /// <summary>All tools offered to non-Claude-API providers: computer actions plus DeskBot's own tools.</summary>
    public static IReadOnlyList<CustomTool> All(bool allowLearning, int screenCount) =>
        [.. Computer, .. BotTools.Definitions(allowLearning, screenCount, windowScreenshot: true)];
}
