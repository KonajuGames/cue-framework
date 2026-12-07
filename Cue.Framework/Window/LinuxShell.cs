using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cue.Framework.Window;

/// <summary>
/// Linux's versions of what <see cref="WindowsShell"/> does on Windows: the desktop's Open and Save dialogs and error
/// boxes (through zenity, or kdialog on KDE without it), the Trash (the freedesktop.org one every file manager shares,
/// so Restore works), keeping the screen awake (through the desktop's screen saver service, and logind's idle
/// inhibitor), and telling a read-only drive.
/// </summary>
public static unsafe partial class LinuxShell
{
    // ----- Dialogs -----

    /// <summary>
    /// The patterns in Windows-style <paramref name="patterns"/> as a dialog's filter wants them, separated by spaces
    /// and in both cases, since Linux's names are case-sensitive and a song may be "SONG.MP3": "*.wav;*.cue" gives
    /// "*.wav *.WAV *.cue *.CUE"; "*" for "*.*".
    /// </summary>
    public static string FilterPatterns(string patterns)
    {
        var extensions = MacShell.Extensions(patterns);
        if (extensions.Count == 0)
            return "*";
        return string.Join(' ', extensions.SelectMany(extension => new[] { "*." + extension.ToLowerInvariant(), "*." + extension.ToUpperInvariant() }).Distinct());
    }

    /// <summary>
    /// zenity's arguments for asking for a file to open of <paramref name="patterns"/>, starting in
    /// <paramref name="folder"/>.
    /// </summary>
    public static IReadOnlyList<string> ZenityOpenArguments(string title, string description, string patterns, string? folder)
    {
        var arguments = new List<string> { "--file-selection", "--title=" + title };
        if (folder is not null && Directory.Exists(folder))
            arguments.Add("--filename=" + Path.TrimEndingDirectorySeparator(folder) + "/");
        arguments.Add($"--file-filter={description} | {FilterPatterns(patterns)}");
        arguments.Add("--file-filter=All files | *");
        return arguments;
    }

    /// <summary>
    /// zenity's arguments for asking where to save, starting with <paramref name="fileName"/> in
    /// <paramref name="folder"/>, offering <paramref name="types"/>; it asks before replacing a file there.
    /// </summary>
    public static IReadOnlyList<string> ZenitySaveArguments(string title, IReadOnlyList<(string Description, string Pattern)> types, string fileName, string? folder)
    {
        var arguments = new List<string> { "--file-selection", "--save", "--confirm-overwrite", "--title=" + title };
        var start = folder is not null && Directory.Exists(folder) ? Path.Combine(folder, fileName) : fileName;
        arguments.Add("--filename=" + start);
        foreach (var (description, pattern) in types)
            arguments.Add($"--file-filter={description} | {FilterPatterns(pattern)}");
        return arguments;
    }

    /// <summary>
    /// Asks for a file to open; its path, or null if none was chosen or there's no dialog to ask with.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static string? AskForFile(string title, (string Description, string Patterns) filter, string? folder)
    {
        var answer = Run("zenity", ZenityOpenArguments(title, filter.Description, filter.Patterns, folder));
        if (answer is Answer.Missing)
        {
            var start = folder is not null && Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            answer = Run("kdialog", ["--title", title, "--getopenfilename", start, $"{FilterPatterns(filter.Patterns)}|{filter.Description}"]);
        }
        return answer is Answer.Given { Text.Length: > 0 } given ? given.Text : null;
    }

    /// <summary>
    /// Asks where to save, offering <paramref name="types"/>. The type is the one whose extension was typed, or the
    /// first, whose extension goes on if none was, as neither zenity nor kdialog says which was chosen.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static (string Path, int Type)? AskWhereToSave(string title, IReadOnlyList<(string Description, string Pattern)> types, string fileName, string? folder)
    {
        var first = types[0].Pattern.TrimStart('*', '.');
        var suggested = Path.HasExtension(fileName) ? fileName : $"{fileName}.{first}";
        var answer = Run("zenity", ZenitySaveArguments(title, types, suggested, folder));
        if (answer is Answer.Missing)
        {
            var start = Path.Combine(folder is not null && Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), suggested);
            var filters = string.Join('\n', types.Select(type => $"{FilterPatterns(type.Pattern)}|{type.Description}"));
            answer = Run("kdialog", ["--title", title, "--getsavefilename", start, filters]);
        }
        return answer is Answer.Given { Text.Length: > 0 } given ? MacShell.TypeOf(given.Text, types) : null;
    }

    /// <summary>
    /// Shows an error box, and waits for it to be put away. Nothing if there's no way to show one.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static void Alert(string title, string message)
    {
        var shown = message.Length > 2000 ? message[..2000] + "..." : message;
        if (Run("zenity", ["--error", "--no-markup", "--title=" + title, "--text=" + shown]) is Answer.Missing)
            Run("kdialog", ["--title", title, "--error", shown]);
    }

    abstract record Answer
    {
        /// <summary>
        /// What the program printed, without the line end, when it ended well.
        /// </summary>
        public sealed record Given(string Text) : Answer;

        /// <summary>
        /// Cancelled, or it failed.
        /// </summary>
        public sealed record None : Answer;

        /// <summary>
        /// The program isn't installed, or there's no screen for it.
        /// </summary>
        public sealed record Missing : Answer;
    }

    static Answer Run(string program, IReadOnlyList<string> arguments)
    {
        if (Environment.GetEnvironmentVariable("DISPLAY") is null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null)
            return new Answer.Missing();
        try
        {
            var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null)
                return new Answer.Missing();
            // Read what's said on both, so neither fills up and stalls it.
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            _ = errors.Result;
            return process.ExitCode == 0 ? new Answer.Given(output.TrimEnd('\n', '\r')) : new Answer.None();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new Answer.Missing();
        }
        catch (InvalidOperationException)
        {
            return new Answer.None();
        }
    }

    // ----- The Trash -----

    /// <summary>
    /// A mounted file system: where it is, what kind it is (ext4, vfat, nfs...), and whether it can only be read.
    /// </summary>
    public readonly record struct Mount(string Point, string Type, bool ReadOnly);

    /// <summary>
    /// The mounts in <paramref name="table"/>, as /proc/self/mounts lists them, with the octal escapes it puts in
    /// for spaces and the like (\040) undone.
    /// </summary>
    public static IReadOnlyList<Mount> ParseMounts(string table)
    {
        var mounts = new List<Mount>();
        foreach (var line in table.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ');
            if (fields.Length < 4)
                continue;
            var options = fields[3].Split(',');
            mounts.Add(new Mount(Unescape(fields[1]), fields[2], options.Contains("ro")));
        }
        return mounts;
    }

    static string Unescape(string field)
    {
        if (!field.Contains('\\'))
            return field;
        var bytes = new List<byte>();
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length && field.AsSpan(i + 1, 3).ToString() is var octal && octal.All(c => c is >= '0' and <= '7'))
            {
                bytes.Add((byte)Convert.ToInt32(octal, 8));
                i += 3;
            }
            else
                bytes.AddRange(Encoding.UTF8.GetBytes(field[i].ToString()));
        }
        return Encoding.UTF8.GetString([.. bytes]);
    }

    /// <summary>
    /// The mount <paramref name="fullPath"/> is on: the one whose point is the longest start of it.
    /// </summary>
    public static Mount? MountOf(string fullPath, IReadOnlyList<Mount> mounts)
    {
        Mount? best = null;
        foreach (var mount in mounts)
        {
            var point = mount.Point.TrimEnd('/');
            var inside = point.Length == 0 || fullPath == point || fullPath.StartsWith(point + "/", StringComparison.Ordinal);
            if (inside && (best is null || point.Length >= best.Value.Point.TrimEnd('/').Length))
                best = mount;
        }
        return best;
    }

    static IReadOnlyList<Mount> Mounts()
    {
        try
        {
            return ParseMounts(File.ReadAllText("/proc/self/mounts"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// File systems on another computer, which have no Trash of their own that anyone would look in.
    /// </summary>
    static readonly HashSet<string> NetworkTypes = ["nfs", "nfs4", "cifs", "smb3", "smbfs", "fuse.sshfs", "9p", "afs", "ceph", "fuse.rclone", "davfs", "fuse.davfs"];

    /// <summary>
    /// Whether deleting <paramref name="path"/> would put it in a Trash, so it can be got back: the user's own for a
    /// file on the same drive as their home, or the drive's own (as a file manager makes on a USB stick) for one on
    /// another, unless that drive is on the network or can only be read.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool CanTrash(string path)
    {
        var mounts = Mounts();
        var full = Path.GetFullPath(path);
        if (MountOf(full, mounts) is not { } mount)
            return false;
        if (MountOf(HomeTrash, mounts) is { } home && home.Point == mount.Point)
            return true;
        return !mount.ReadOnly && !NetworkTypes.Contains(mount.Type);
    }

    /// <summary>
    /// The user's own Trash: Trash in $XDG_DATA_HOME, or ~/.local/share without it.
    /// </summary>
    public static string HomeTrash =>
        Path.Combine(
            Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data && Path.IsPathRooted(data)
                ? data
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
            "Trash"
        );

    /// <summary>
    /// Moves a file or folder to the Trash, so a file manager can restore it. Returns why it couldn't, or null once
    /// it's gone.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static string? MoveToTrash(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!File.Exists(full) && !Directory.Exists(full))
            return "It isn't there";

        var mounts = Mounts();
        var mount = MountOf(full, mounts);
        var home = MountOf(HomeTrash, mounts);
        if (mount is null || home is null || mount.Value.Point == home.Value.Point)
            return MoveToTrash(full, HomeTrash, full, DateTime.Now);

        // On another drive, the drive's own Trash, as the file can't be moved off it: .Trash/<uid> if the drive has a
        // shared .Trash that's safe to use, otherwise .Trash-<uid>. Paths there are kept relative to the drive.
        if (mount.Value.ReadOnly || NetworkTypes.Contains(mount.Value.Type))
            return "That drive has no Trash";
        var top = mount.Value.Point;
        var uid = getuid().ToString(CultureInfo.InvariantCulture);
        var shared = Path.Combine(top, ".Trash");
        var trash = IsSafeSharedTrash(shared) ? Path.Combine(shared, uid) : Path.Combine(top, ".Trash-" + uid);
        return MoveToTrash(full, trash, Path.GetRelativePath(top, full), DateTime.Now);
    }

    /// <summary>
    /// Whether <paramref name="folder"/> is a drive's shared Trash, which the freedesktop.org spec trusts only if it's
    /// a real folder, not a link, with the sticky bit set, so no one can take another's things out of it.
    /// </summary>
    static bool IsSafeSharedTrash(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.Exists && info.LinkTarget is null && (info.UnixFileMode & UnixFileMode.StickyBit) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Moves <paramref name="fullPath"/> into <paramref name="trash"/> (its "files" folder, with a note of where it was
    /// in "info"), recording <paramref name="recordedPath"/> as where it came from and <paramref name="when"/>. Its
    /// name there is its own, or with ".2", ".3" and on put in before the extension if that's taken. Returns why it
    /// couldn't, or null once it's gone.
    /// </summary>
    public static string? MoveToTrash(string fullPath, string trash, string recordedPath, DateTime when)
    {
        string files, info;
        try
        {
            files = Path.Combine(trash, "files");
            info = Path.Combine(trash, "info");
            foreach (var folder in new[] { trash, files, info })
            {
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(folder);
                else
                    Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Couldn't make the Trash ({e.Message})";
        }

        var name = Path.GetFileName(fullPath);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var note = TrashInfo(recordedPath, when);
        for (var copy = 1; copy < 10000; copy++)
        {
            var trashName = copy == 1 ? name : $"{stem}.{copy}{extension}";
            var infoPath = Path.Combine(info, trashName + ".trashinfo");
            var trashed = Path.Combine(files, trashName);

            // The note is made first, and only if there's none by that name, so two deletions can't take one name.
            try
            {
                using var stream = new FileStream(infoPath, FileMode.CreateNew, FileAccess.Write);
                stream.Write(Encoding.UTF8.GetBytes(note));
            }
            catch (IOException) when (File.Exists(infoPath))
            {
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"Couldn't write in the Trash ({e.Message})";
            }

            if (File.Exists(trashed) || Directory.Exists(trashed))
            {
                // Left there without its note, by something else; leave it be and take another name.
                File.Delete(infoPath);
                continue;
            }

            try
            {
                if (Directory.Exists(fullPath))
                    Directory.Move(fullPath, trashed);
                else
                    File.Move(fullPath, trashed);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                File.Delete(infoPath);
                return $"Couldn't move it to the Trash ({e.Message})";
            }
        }
        return "The Trash has too many with that name";
    }

    /// <summary>
    /// The .trashinfo note for a file deleted from <paramref name="recordedPath"/> at <paramref name="when"/>, in local
    /// time as the spec has it.
    /// </summary>
    public static string TrashInfo(string recordedPath, DateTime when) =>
        $"[Trash Info]\nPath={EncodePath(recordedPath)}\nDeletionDate={when.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}\n";

    /// <summary>
    /// <paramref name="path"/> escaped as in a URL, its slashes kept: "/home/me/Song #1.mp3" gives
    /// "/home/me/Song%20%231.mp3".
    /// </summary>
    public static string EncodePath(string path)
    {
        var encoded = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            var c = (char)b;
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' or '~' or '/')
                encoded.Append(c);
            else
                encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return encoded.ToString();
    }

    /// <summary>
    /// Whether the drive at <paramref name="root"/> can only be read: mounted read-only, as a CD or a locked card is.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool IsReadOnlyVolume(string root) =>
        MountOf(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) is { Length: > 0 } full ? full : "/", Mounts()) is { ReadOnly: true };

    [LibraryImport("libc")]
    private static partial uint getuid();

    // ----- Keeping awake -----

    static uint _screenSaverCookie;
    static Process? _inhibitor;

    /// <summary>
    /// Keeps the screen from blanking and the computer from sleeping when left alone, or lets them again: through
    /// the desktop's screen saver service (GNOME, KDE, Xfce and others have one) and logind's idle inhibitor, as
    /// systemd-inhibit takes it. True if either took.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool KeepAwake(bool awake, string appName)
    {
        if (awake)
        {
            var screen = _screenSaverCookie != 0 || (_screenSaverCookie = SessionBus.InhibitScreenSaver(appName, "Playing a set")) != 0;
            var idle = _inhibitor is { HasExited: false } || StartInhibitor(appName);
            return screen || idle;
        }

        if (_screenSaverCookie != 0)
        {
            SessionBus.UninhibitScreenSaver(_screenSaverCookie);
            _screenSaverCookie = 0;
        }
        try
        {
            if (_inhibitor is { HasExited: false })
                _inhibitor.Kill();
        }
        catch (InvalidOperationException)
        {
            // It had gone already.
        }
        _inhibitor?.Dispose();
        _inhibitor = null;
        return true;
    }

    /// <summary>
    /// Holds logind's idle inhibitor with a process that lasts as long as the app does, even if the app is killed.
    /// </summary>
    static bool StartInhibitor(string appName)
    {
        try
        {
            var start = new ProcessStartInfo("systemd-inhibit") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in new[]
            {
                "--what=idle", "--who=" + appName, "--why=Playing a set", "--mode=block",
                "tail", "--pid=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "-f", "/dev/null",
            })
                start.ArgumentList.Add(argument);
            _inhibitor = Process.Start(start);
            if (_inhibitor is null)
                return false;
            // It fails at once without logind (in a container, say); otherwise it waits on the tail.
            if (_inhibitor.WaitForExit(200))
            {
                _inhibitor.Dispose();
                _inhibitor = null;
                return false;
            }
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The org.freedesktop.ScreenSaver service on the session bus, through libdbus. The connection stays open while
    /// the app runs, as the inhibition lasts only as long as it.
    /// </summary>
    static partial class SessionBus
    {
        const int DBUS_BUS_SESSION = 0;
        const int DBUS_TYPE_STRING = 's';
        const int DBUS_TYPE_UINT32 = 'u';
        const int TIMEOUT_MS = 2000;

        static nint _connection;
        static bool _unavailable;

        /// <summary>
        /// The cookie that lets the screen saver go again; 0 if there's no service to ask, or it said no.
        /// </summary>
        public static uint InhibitScreenSaver(string appName, string reason)
        {
            var reply = Call("Inhibit", appName, reason);
            if (reply == 0)
                return 0;
            try
            {
                var iterator = stackalloc byte[ITERATOR_SIZE];
                uint cookie = 0;
                if (dbus_message_iter_init(reply, iterator) != 0 && dbus_message_iter_get_arg_type(iterator) == DBUS_TYPE_UINT32)
                    dbus_message_iter_get_basic(iterator, &cookie);
                return cookie;
            }
            finally
            {
                dbus_message_unref(reply);
            }
        }

        public static void UninhibitScreenSaver(uint cookie)
        {
            var reply = Call("UnInhibit", cookie: cookie);
            if (reply != 0)
                dbus_message_unref(reply);
        }

        /// <summary>
        /// DBusMessageIter is 72 bytes on 64-bit systems; room to spare.
        /// </summary>
        const int ITERATOR_SIZE = 128;

        static nint Call(string method, string? first = null, string? second = null, uint cookie = 0)
        {
            try
            {
                if (_unavailable)
                    return 0;
                if (_connection == 0)
                {
                    var error = stackalloc byte[ERROR_SIZE];
                    dbus_error_init(error);
                    _connection = dbus_bus_get(DBUS_BUS_SESSION, error);
                    dbus_error_free(error);
                    if (_connection == 0)
                    {
                        _unavailable = true;
                        return 0;
                    }
                    // The app goes on if the bus does.
                    dbus_connection_set_exit_on_disconnect(_connection, 0);
                }

                var message = dbus_message_new_method_call("org.freedesktop.ScreenSaver", "/org/freedesktop/ScreenSaver", "org.freedesktop.ScreenSaver", method);
                if (message == 0)
                    return 0;
                try
                {
                    var iterator = stackalloc byte[ITERATOR_SIZE];
                    dbus_message_iter_init_append(message, iterator);
                    if (first is not null && second is not null)
                    {
                        AppendString(iterator, first);
                        AppendString(iterator, second);
                    }
                    else
                        dbus_message_iter_append_basic(iterator, DBUS_TYPE_UINT32, &cookie);

                    var error = stackalloc byte[ERROR_SIZE];
                    dbus_error_init(error);
                    var reply = dbus_connection_send_with_reply_and_block(_connection, message, TIMEOUT_MS, error);
                    dbus_error_free(error);
                    return reply;
                }
                finally
                {
                    dbus_message_unref(message);
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                _unavailable = true;
                return 0;
            }
        }

        static void AppendString(byte* iterator, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text + "\0");
            fixed (byte* pointer = bytes)
            {
                var value = pointer;
                dbus_message_iter_append_basic(iterator, DBUS_TYPE_STRING, &value);
            }
        }

        /// <summary>
        /// DBusError is two pointers, some flags and padding; room to spare.
        /// </summary>
        const int ERROR_SIZE = 64;

        const string DBUS = "libdbus-1.so.3";

        [LibraryImport(DBUS)]
        private static partial nint dbus_bus_get(int type, byte* error);

        [LibraryImport(DBUS)]
        private static partial void dbus_connection_set_exit_on_disconnect(nint connection, int exit);

        [LibraryImport(DBUS)]
        private static partial void dbus_error_init(byte* error);

        [LibraryImport(DBUS)]
        private static partial void dbus_error_free(byte* error);

        [LibraryImport(DBUS, StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint dbus_message_new_method_call(string destination, string path, string iface, string method);

        [LibraryImport(DBUS)]
        private static partial void dbus_message_unref(nint message);

        [LibraryImport(DBUS)]
        private static partial void dbus_message_iter_init_append(nint message, byte* iterator);

        [LibraryImport(DBUS)]
        private static partial int dbus_message_iter_append_basic(byte* iterator, int type, void* value);

        [LibraryImport(DBUS)]
        private static partial int dbus_message_iter_init(nint message, byte* iterator);

        [LibraryImport(DBUS)]
        private static partial int dbus_message_iter_get_arg_type(byte* iterator);

        [LibraryImport(DBUS)]
        private static partial void dbus_message_iter_get_basic(byte* iterator, void* value);

        [LibraryImport(DBUS)]
        private static partial nint dbus_connection_send_with_reply_and_block(nint connection, nint message, int timeoutMs, byte* error);
    }
}
