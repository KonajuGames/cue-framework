using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Cue.Framework.Window;

/// <summary>
/// The Mac keys held with a menu item's <see cref="MacMenuItem.Key"/>; Cmd on its own unless told otherwise.
/// </summary>
[Flags]
public enum MacKeys : ulong
{
    None = 0,
    Shift = 1 << 17,
    Control = 1 << 18,
    Option = 1 << 19,
    Command = 1 << 20,
}

/// <summary>
/// One item on a Mac menu: <see cref="Chosen"/> run when it's chosen, or else <see cref="Standard"/>, an AppKit action
/// sent along the responder chain (such as "performMiniaturize:"), which AppKit enables and names itself.
/// <see cref="Key"/> is its key equivalent ("z", or "\b" for Delete), with <see cref="Keys"/> held; a menu takes its
/// keys before the window sees them. <see cref="Enabled"/>, <see cref="Checked"/> and <see cref="TitleNow"/> are asked
/// each time the menu's shown or its key pressed. A title of "-" is a separator.
/// </summary>
public sealed record MacMenuItem(
    string Title,
    Action? Chosen = null,
    string Key = "",
    MacKeys Keys = MacKeys.Command,
    Func<bool>? Enabled = null,
    Func<bool>? Checked = null,
    Func<string>? TitleNow = null,
    string? Standard = null,
    IReadOnlyList<MacMenuItem>? Submenu = null
)
{
    public static readonly MacMenuItem Separator = new("-");
}

/// <summary>
/// One menu on the menu bar. The first is the application menu, under the app's name in bold whatever its title.
/// </summary>
/// <param name="Role">Window, so AppKit lists the app's windows on it; Help, so it has the Mac's help search; or
/// Services, for a submenu AppKit fills.</param>
public sealed record MacMenu(string Title, IReadOnlyList<MacMenuItem> Items, MacMenuRole Role = MacMenuRole.None);

public enum MacMenuRole
{
    None,
    Window,
    Help,
}

/// <summary>
/// The Mac's own menu bar for the app, in place of the bare one GLFW gives it, built through the Objective-C runtime:
/// one object answers every item, by its tag, and says whether each is enabled and checked as AppKit asks.
/// </summary>
[SupportedOSPlatform("macos")]
public static unsafe partial class MacMenuBar
{
    const string OBJC = "/usr/lib/libobjc.A.dylib";

    // What the tags stand for; kept for good, as the menu bar is.
    static readonly List<MacMenuItem> Items = [];
    static nint _target;

    /// <summary>
    /// Puts <paramref name="menus"/> on the menu bar, replacing whatever's there. Call it on the main thread, after
    /// GLFW's started; the items' actions run there too, as AppKit handles events in Glfw.PollEvents.
    /// </summary>
    public static void Install(IReadOnlyList<MacMenu> menus)
    {
        // AppKit's own "Enter Full Screen" would otherwise join a menu that already has one.
        var defaults = Send(Class("NSUserDefaults"), Selector("standardUserDefaults"));
        SendBool(defaults, Selector("setBool:forKey:"), false, String("NSFullScreenMenuItemEverywhere"));

        _target = Send(Send(TargetClass(), Selector("alloc")), Selector("init"));
        var app = Send(Class("NSApplication"), Selector("sharedApplication"));
        var bar = NewMenu("");
        foreach (var menu in menus)
        {
            var holder = NewItem(menu.Title, 0, "");
            var submenu = Build(menu.Title, menu.Items, app);
            Send(holder, Selector("setSubmenu:"), submenu);
            Send(bar, Selector("addItem:"), holder);
            if (menu.Role == MacMenuRole.Window)
                Send(app, Selector("setWindowsMenu:"), submenu);
            else if (menu.Role == MacMenuRole.Help)
                Send(app, Selector("setHelpMenu:"), submenu);
        }
        Send(app, Selector("setMainMenu:"), bar);
    }

    static nint Build(string title, IReadOnlyList<MacMenuItem> items, nint app)
    {
        var menu = NewMenu(title);
        foreach (var item in items)
        {
            nint native;
            if (item.Title == "-")
                native = Send(Class("NSMenuItem"), Selector("separatorItem"));
            else if (item.Submenu is { } children)
            {
                native = NewItem(item.Title, 0, "");
                var submenu = Build(item.Title, children, app);
                Send(native, Selector("setSubmenu:"), submenu);
                // An empty Services submenu is AppKit's to fill.
                if (children.Count == 0)
                    Send(app, Selector("setServicesMenu:"), submenu);
            }
            else if (item.Standard is { } standard)
                native = NewItem(item.Title, Selector(standard), item.Key);
            else
            {
                native = NewItem(item.Title, Selector("chosen:"), item.Key);
                Send(native, Selector("setTarget:"), _target);
                Items.Add(item);
                SendLong(native, Selector("setTag:"), Items.Count);
            }
            if (item.Title != "-" && item.Key.Length > 0)
                SendLong(native, Selector("setKeyEquivalentModifierMask:"), (long)item.Keys);
            Send(menu, Selector("addItem:"), native);
        }
        return menu;
    }

    static nint NewMenu(string title) => Send(Send(Class("NSMenu"), Selector("alloc")), Selector("initWithTitle:"), String(title));

    static nint NewItem(string title, nint action, string key) =>
        Send(Send(Class("NSMenuItem"), Selector("alloc")), Selector("initWithTitle:action:keyEquivalent:"), String(title), action, String(key));

    static nint String(string text) => SendUtf8(Class("NSString"), Selector("stringWithUTF8String:"), text);

    static MacMenuItem? ItemOf(nint sender)
    {
        var tag = (int)SendLongResult(sender, Selector("tag"));
        return tag >= 1 && tag <= Items.Count ? Items[tag - 1] : null;
    }

    // The class of the object every item's sent to, made once: chosen: runs an item, validateMenuItem: enables,
    // checks and names it.
    static nint TargetClass()
    {
        const string NAME = "CueMenuTarget";
        var existing = objc_getClass(NAME);
        if (existing != 0)
            return existing;
        var made = objc_allocateClassPair(objc_getClass("NSObject"), NAME, 0);
        class_addMethod(made, Selector("chosen:"), (nint)(delegate* unmanaged<nint, nint, nint, void>)&Chosen, "v@:@");
        class_addMethod(made, Selector("validateMenuItem:"), (nint)(delegate* unmanaged<nint, nint, nint, byte>)&Validate, "c@:@");
        objc_registerClassPair(made);
        return made;
    }

    [UnmanagedCallersOnly]
    static void Chosen(nint self, nint selector, nint sender)
    {
        try
        {
            ItemOf(sender)?.Chosen?.Invoke();
        }
        catch (Exception e)
        {
            // Nothing may be thrown back into AppKit.
            Console.Error.WriteLine($"A menu item failed: {e}");
        }
    }

    [UnmanagedCallersOnly]
    static byte Validate(nint self, nint selector, nint sender)
    {
        try
        {
            if (ItemOf(sender) is not { } item)
                return 1;
            if (item.TitleNow is { } title)
                Send(sender, Selector("setTitle:"), String(title()));
            if (item.Checked is { } isChecked)
                SendLong(sender, Selector("setState:"), isChecked() ? 1 : 0);
            return item.Enabled?.Invoke() is false ? (byte)0 : (byte)1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"A menu item couldn't be checked: {e}");
            return 0;
        }
    }

    static nint Class(string name) => objc_getClass(name);

    static nint Selector(string name) => sel_registerName(name);

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);

    [LibraryImport(OBJC)]
    private static partial void objc_registerClassPair(nint cls);

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool class_addMethod(nint cls, nint selector, nint implementation, string types);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint argument);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint first, nint second, nint third);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SendUtf8(nint receiver, nint selector, string argument);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial void SendLong(nint receiver, nint selector, long argument);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial long SendLongResult(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial void SendBool(nint receiver, nint selector, [MarshalAs(UnmanagedType.U1)] bool value, nint key);
}
