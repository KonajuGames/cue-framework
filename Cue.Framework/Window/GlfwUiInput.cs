using System.Text;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Cue.Framework.UI;

namespace Cue.Framework.Window;

/// <summary>
/// Feeds a GLFW window's mouse, keyboard and text events into a <see cref="Root"/>, shows the cursor it asks for
/// and connects <see cref="Clipboard"/> to the system clipboard. Dispose before the window.
/// </summary>
public sealed class GlfwUiInput : IDisposable
{
    readonly GlfwWindow _window;
    readonly Root _ui;
    readonly GlfwCursor _handCursor;
    readonly GlfwCursor _textCursor;
    readonly GlfwCursor _resizeCursor;
    readonly GlfwCursor _resizeVerticalCursor;
    readonly GlfwCursor _moveCursor;
    Cursor _shownCursor = Cursor.Arrow;
    readonly HashSet<GlfwKey> _keysHeldByUi = [];

    /// <summary>
    /// What the Ctrl key is called where the app runs, for shortcuts written out: "Cmd" on a Mac, where Cmd does what
    /// Ctrl does elsewhere (Ctrl still works too), and "Ctrl" everywhere else.
    /// </summary>
    public static string CtrlName { get; } = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";

    /// <summary>
    /// A key event the UI didn't use, releases included, for the app's own shortcuts. Subscribe to this instead of
    /// the window's OnKey, so typing in a text box doesn't also trigger them.
    /// </summary>
    public event Action<GlfwKey, GlfwKeyAction, GlfwModifier>? UnhandledKey;

    /// <summary>
    /// Files were dragged from outside the app and dropped on the window, at the given point in framebuffer pixels.
    /// </summary>
    public event Action<float2, string[]>? FilesDropped;

    /// <summary>
    /// Something went wrong handling an event, in the UI or the app's handlers of it. That event is dropped and the
    /// app carries on, since the decks play on regardless; with nothing listening, it's thrown on as before.
    /// </summary>
    public event Action<Exception>? Failed;

    public GlfwUiInput(GlfwWindow window, Root ui)
    {
        _window = window;
        _ui = ui;
        _handCursor = Glfw.CreateCursor(GlfwStandardCursor.PointingHand);
        _textCursor = Glfw.CreateCursor(GlfwStandardCursor.IBeam);
        _resizeCursor = Glfw.CreateCursor(GlfwStandardCursor.ResizeEw);
        _resizeVerticalCursor = Glfw.CreateCursor(GlfwStandardCursor.ResizeNs);
        _moveCursor = Glfw.CreateCursor(GlfwStandardCursor.ResizeAll);

        Clipboard.GetText = () => Glfw.Clipboard;
        Clipboard.SetText = text => Glfw.Clipboard = text;

        window.OnCursorPos += OnCursorPos;
        window.OnCursorEnter += OnCursorEnter;
        window.OnMouseButton += OnMouseButton;
        window.OnScroll += OnScroll;
        window.OnKey += OnKey;
        window.OnChar += OnChar;
        window.OnDrop += OnDrop;
    }

    void OnDrop(GlfwWindow window, int count, string[] paths) => Guard(() => FilesDropped?.Invoke(ToFramebuffer(window.CursorPos), paths));

    /// <summary>
    /// Handles an event, passing anything that goes wrong to <see cref="Failed"/> rather than up through GLFW.
    /// </summary>
    void Guard(Action handle)
    {
        try
        {
            handle();
        }
        catch (Exception e) when (Failed is not null)
        {
            Failed(e);
        }
    }

    /// <summary>
    /// GLFW reports the cursor in window coordinates, which differ from framebuffer pixels on high-DPI displays.
    /// </summary>
    float2 ToFramebuffer(double2 windowPosition)
    {
        var windowSize = _window.Size;
        var framebufferSize = _window.FramebufferSize;
        var scale =
            windowSize.X > 0 && windowSize.Y > 0
                ? new float2((float)framebufferSize.X / windowSize.X, (float)framebufferSize.Y / windowSize.Y)
                : new float2(1, 1);
        // Into the UI's units, from the screen's pixels.
        return new float2((float)windowPosition.X, (float)windowPosition.Y) * scale / _ui.Scale;
    }

    void OnCursorPos(GlfwWindow window, double2 position) =>
        Guard(() =>
        {
            _ui.MouseMove(ToFramebuffer(position));
            UpdateCursor();
        });

    void OnCursorEnter(GlfwWindow window, bool entered) =>
        Guard(() =>
        {
            if (entered)
                _ui.MouseMove(ToFramebuffer(window.CursorPos));
            else
                _ui.MouseLeave();
            UpdateCursor();
        });

    void OnMouseButton(GlfwWindow window, GlfwMouseButton button, GlfwButtonAction action, GlfwModifier mods) =>
        Guard(() =>
        {
            MouseButton? uiButton = button switch
            {
                GlfwMouseButton.Left => MouseButton.Left,
                GlfwMouseButton.Right => MouseButton.Right,
                GlfwMouseButton.Middle => MouseButton.Middle,
                _ => null,
            };
            if (uiButton is { } b)
                _ui.MouseButton(b, action == GlfwButtonAction.Press, ToModifiers(mods));
            UpdateCursor();
        });

    void OnScroll(GlfwWindow window, double2 offset) =>
        Guard(() =>
        {
            // X comes from a tilt wheel or a sideways touchpad swipe. Holding Shift turns an ordinary wheel sideways,
            // as in most apps; GLFW's scroll event carries no modifiers, so ask for Shift directly.
            var notches = new float2((float)offset.X, (float)offset.Y);
            var shift =
                window.GetKey(GlfwKey.LeftShift) != GlfwKeyAction.Release
                || window.GetKey(GlfwKey.RightShift) != GlfwKeyAction.Release;
            if (shift && notches.X == 0)
                notches = new float2(notches.Y, 0);
            _ui.MouseWheel(notches);
        });

    /// <summary>
    /// Presses and lets go of <paramref name="key"/> with <paramref name="mods"/> as if typed: to the UI first, such as
    /// a focused text box, then to <see cref="UnhandledKey"/>. A Mac's menu takes the keys it has items for before the
    /// window sees them, so its items press them here to do what they always did.
    /// </summary>
    public void Press(GlfwKey key, GlfwModifier mods)
    {
        OnKey(_window, key, 0, GlfwKeyAction.Press, mods);
        OnKey(_window, key, 0, GlfwKeyAction.Release, mods);
    }

    void OnKey(GlfwWindow window, GlfwKey key, int scancode, GlfwKeyAction action, GlfwModifier mods) =>
        Guard(() =>
        {
            // From the keys' state rather than mods, which on a modifier's own press or release may or may not
            // count it yet. GLFW has updated the state before calling, and releases every key when the window loses
            // focus, so Alt+Tab doesn't leave Alt held.
            _ui.ModifiersHeld(HeldModifiers(window));

            bool handled;
            if (action == GlfwKeyAction.Release)
            {
                // The UI ignores releases, but one whose press it used shouldn't reach the app on its own.
                handled = _keysHeldByUi.Remove(key);
            }
            else
            {
                handled = _ui.KeyDown(ToKey(key), ToModifiers(mods));
                if (handled)
                    _keysHeldByUi.Add(key);
            }

            if (!handled)
                UnhandledKey?.Invoke(key, action, CommandAsControl(mods));
        });

    void OnChar(GlfwWindow window, uint codePoint) =>
        Guard(() =>
        {
            if (Rune.TryCreate(codePoint, out var rune))
                _ui.TextInput(rune);
        });

    static Modifiers HeldModifiers(GlfwWindow window)
    {
        bool Down(GlfwKey left, GlfwKey right) => window.GetKey(left) != GlfwKeyAction.Release || window.GetKey(right) != GlfwKeyAction.Release;
        var held = Modifiers.None;
        if (Down(GlfwKey.LeftShift, GlfwKey.RightShift))
            held |= Modifiers.Shift;
        if (Down(GlfwKey.LeftControl, GlfwKey.RightControl))
            held |= Modifiers.Control;
        if (Down(GlfwKey.LeftAlt, GlfwKey.RightAlt))
            held |= Modifiers.Alt;
        if (Down(GlfwKey.LeftSuper, GlfwKey.RightSuper))
            held |= Modifiers.Super;
        return OperatingSystem.IsMacOS() && (held & Modifiers.Super) != 0 ? held | Modifiers.Control : held;
    }

    // GLFW's Shift, Control, Alt and Super bits match Modifiers; Caps Lock and Num Lock are dropped.
    static Modifiers ToModifiers(GlfwModifier mods) => (Modifiers)((int)CommandAsControl(mods) & 0xF);

    /// <summary>
    /// <paramref name="mods"/> with Control added while Cmd (Super) is held on a Mac, so Cmd + Z and the rest do what
    /// Ctrl + Z does elsewhere.
    /// </summary>
    public static GlfwModifier CommandAsControl(GlfwModifier mods) =>
        OperatingSystem.IsMacOS() && (mods & GlfwModifier.Super) != 0 ? mods | GlfwModifier.Control : mods;

    /// <summary>
    /// A GLFW key as the UI knows it (<see cref="Key.Other"/> for one it doesn't).
    /// </summary>
    public static Key ToUiKey(GlfwKey key) => ToKey(key);

    static Key ToKey(GlfwKey key) =>
        key switch
        {
            GlfwKey.Tab => Key.Tab,
            GlfwKey.Enter or GlfwKey.KpEnter => Key.Enter,
            GlfwKey.Escape => Key.Escape,
            GlfwKey.Space => Key.Space,
            GlfwKey.Backspace => Key.Backspace,
            GlfwKey.Delete => Key.Delete,
            GlfwKey.Left => Key.Left,
            GlfwKey.Right => Key.Right,
            GlfwKey.Up => Key.Up,
            GlfwKey.Down => Key.Down,
            GlfwKey.Home => Key.Home,
            GlfwKey.End => Key.End,
            GlfwKey.PageUp => Key.PageUp,
            GlfwKey.PageDown => Key.PageDown,
            GlfwKey.A => Key.A,
            GlfwKey.B => Key.B,
            GlfwKey.S => Key.S,
            GlfwKey.W => Key.W,
            GlfwKey.C => Key.C,
            GlfwKey.D => Key.D,
            GlfwKey.V => Key.V,
            GlfwKey.X => Key.X,
            GlfwKey.Y => Key.Y,
            GlfwKey.Z => Key.Z,
            GlfwKey.E => Key.E,
            GlfwKey.F => Key.F,
            GlfwKey.G => Key.G,
            GlfwKey.H => Key.H,
            GlfwKey.I => Key.I,
            GlfwKey.J => Key.J,
            GlfwKey.K => Key.K,
            GlfwKey.L => Key.L,
            GlfwKey.M => Key.M,
            GlfwKey.N => Key.N,
            GlfwKey.O => Key.O,
            GlfwKey.P => Key.P,
            GlfwKey.Q => Key.Q,
            GlfwKey.R => Key.R,
            GlfwKey.T => Key.T,
            GlfwKey.U => Key.U,
            GlfwKey.F10 => Key.F10,
            _ => Key.Other,
        };

    /// <summary>
    /// Applies the UI's cursor if it changed. Also call after <see cref="Root.Layout"/>, since a layout change can
    /// move a button under a still cursor.
    /// </summary>
    public void UpdateCursor()
    {
        var wanted = _ui.Cursor;
        if (wanted == _shownCursor)
            return;
        _window.SetCursor(
            wanted switch
            {
                Cursor.Hand => _handCursor,
                Cursor.Text => _textCursor,
                Cursor.ResizeHorizontal => _resizeCursor,
                Cursor.ResizeVertical => _resizeVerticalCursor,
                Cursor.Move or Cursor.Grab => _moveCursor,
                _ => default,
            }
        );
        _shownCursor = wanted;
    }

    public void Dispose()
    {
        _window.OnCursorPos -= OnCursorPos;
        _window.OnCursorEnter -= OnCursorEnter;
        _window.OnMouseButton -= OnMouseButton;
        _window.OnScroll -= OnScroll;
        _window.OnKey -= OnKey;
        _window.OnChar -= OnChar;
        _window.SetCursor(default);
        _handCursor.Dispose();
        _textCursor.Dispose();
        _resizeCursor.Dispose();
        _resizeVerticalCursor.Dispose();
        _moveCursor.Dispose();
        Clipboard.GetText = () => null;
        Clipboard.SetText = _ => { };
    }
}
