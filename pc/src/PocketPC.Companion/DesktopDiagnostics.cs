using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PocketPC.Core.Remote.Desktop;
using PocketPC.Core.Remote.Input;

namespace PocketPC.Companion;

/// <summary>
/// "PocketPC.exe --test-desktop [file]": the phone's desktop helpers on this Windows: the clipboard both ways (with
/// accents, and a password manager's text left alone), the window list and bringing a window to the front, the Start
/// menu's apps, opening a pinned file, the pointer's size (put back afterwards), and the shortcuts in real Notepad,
/// checked by what ends up in its file. The person's clipboard text is put back at the end.
/// </summary>
internal static class DesktopDiagnostics
{
    private const int CutRounds = 6;
    private const string Italian = "Perché no? È già lunedì: più tardi andrò in città, così finirà.";

    public static void Run(string? file)
    {
        file ??= Path.Combine(Path.GetTempPath(), "pocketpc-desktop.json");
        object report;
        try
        {
            ApplicationConfiguration.Initialize();
            report = Test();
        }
        catch (Exception e)
        {
            report = new { error = e.ToString() };
        }

        File.WriteAllText(file, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object Test()
    {
        var injector = new WindowsInputInjector(NullLogger.Instance);
        var backend = new WindowsDesktopBackend(injector.Elevated, NullLogger.Instance);
        var before = backend.ReadClipboard();

        var clipboard = Clipboard(backend);
        var windows = WindowsCheck(backend);
        var apps = backend.Apps();
        var opened = OpenCheck(backend);
        var pointer = PointerCheck(backend);
        var notepad = NotepadCheck(injector, backend);

        if (before is { Kind: "text", Text: { } text })
        {
            backend.WriteClipboard(text);
        }

        return new
        {
            elevated = injector.Elevated,
            clipboard,
            windows,
            apps = new { count = apps.Count, some = apps.Take(5).Select(a => a.Name) },
            opened,
            pointer,
            notepad,
        };
    }

    private static object Clipboard(WindowsDesktopBackend backend)
    {
        var written = backend.WriteClipboard(Italian);
        var back = backend.ReadClipboard();

        // What a password manager puts there: the text plus "leave this alone".
        var secret = OnSta(() =>
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, "secret");
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([1, 0, 0, 0]));
            System.Windows.Forms.Clipboard.SetDataObject(data, true, 10, 50);
            return true;
        });
        return new { written, sameText = back.Text == Italian, readKind = back.Kind, secretWritten = secret, secretKind = backend.ReadClipboard().Kind };
    }

    private static object WindowsCheck(WindowsDesktopBackend backend)
    {
        using var first = new Form { Text = "PocketPC window one", Bounds = new Rectangle(100, 100, 300, 200), StartPosition = FormStartPosition.Manual };
        using var second = new Form { Text = "PocketPC window two", Bounds = new Rectangle(150, 150, 300, 200), StartPosition = FormStartPosition.Manual };
        first.Show();
        Pump(200);
        second.Show();
        second.Activate();
        Pump(400);

        var list = backend.Windows();
        var one = list.FirstOrDefault(w => w.Title == first.Text);
        var brought = one is not null && WhilePumping(() => backend.Activate(one.Id));
        first.WindowState = FormWindowState.Minimized;
        Pump(300);
        var minimizedSeen = backend.Windows().FirstOrDefault(w => w.Title == first.Text)?.Minimized == true;
        var restored = one is not null && WhilePumping(() => backend.Activate(one.Id));
        Pump(200);
        return new
        {
            count = list.Count,
            bothListed = one is not null && list.Any(w => w.Title == second.Text),
            app = one?.App,
            brought,
            minimizedSeen,
            restoredFromMinimized = restored && first.WindowState != FormWindowState.Minimized,
            goneRefused = !WhilePumping(() => backend.Activate(0x7FFFFFF0)),
        };
    }

    /// <summary>A pinned file opens: a small command file that leaves a mark.</summary>
    private static object OpenCheck(WindowsDesktopBackend backend)
    {
        var folder = Directory.CreateTempSubdirectory("pocketpc-open").FullName;
        try
        {
            var mark = Path.Combine(folder, "opened.txt");
            var command = Path.Combine(folder, "mark this.cmd");
            File.WriteAllText(command, $"@echo opened> \"{mark}\"\r\n");
            var error = backend.Open(new LauncherItem("1", "file", "mark", command));
            var until = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(mark) && DateTime.UtcNow < until)
            {
                Pump(100);
            }

            var missing = backend.Open(new LauncherItem("2", "file", "gone", Path.Combine(folder, "gone.txt")));
            return new { error, opened = File.Exists(mark), missing };
        }
        finally
        {
            Pump(300);
            try
            {
                Directory.Delete(folder, true);
            }
            catch (IOException)
            {
                // Still in use for a moment: Windows clears its temporary folder itself.
            }
        }
    }

    private static object PointerCheck(WindowsDesktopBackend backend)
    {
        var original = backend.PointerSize;
        var set = backend.SetPointerSize(96);
        Pump(200);
        var during = backend.PointerSize;
        var back = backend.SetPointerSize(original ?? 32);
        Pump(200);
        return new { original, set, during, back, after = backend.PointerSize };
    }

    /// <summary>
    /// The phone's messages into Notepad: type a sentence, select all, copy, cut, paste, undo, save, a sticky modifier
    /// with a typed letter, and Alt+F4. Each step is checked by what Notepad saves to its file.
    /// </summary>
    private static object NotepadCheck(WindowsInputInjector injector, WindowsDesktopBackend backend)
    {
        var folder = Directory.CreateTempSubdirectory("pocketpc-notepad").FullName;
        var file = Path.Combine(folder, "shortcuts.txt");
        File.WriteAllText(file, "start", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Process? notepad = null;
        try
        {
            notepad = Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { file } });
            DesktopWindow? window = null;
            var until = DateTime.UtcNow.AddSeconds(20);
            while (window is null && DateTime.UtcNow < until)
            {
                Pump(200);
                window = backend.Windows().FirstOrDefault(w => w.Title.Contains("shortcuts", StringComparison.OrdinalIgnoreCase));
            }

            if (window is null)
            {
                return new { ran = false, note = "Notepad's window didn't appear" };
            }

            var front = WhilePumping(() => backend.Activate(window.Id));
            var log = new List<string>();
            var session = new TouchpadSession(injector, () => null, (what, result) => log.Add(what + " | " + result));
            session.Start();
            void Send(object message, int wait = 200)
            {
                session.Handle(JsonSerializer.Serialize(message));
                Pump(wait);
            }

            // Ctrl+S once, then wait for what should be in the file (Notepad saves in its own time). The last text read
            // comes back either way, so a shortcut that did nothing still shows.
            var savedMs = new List<long>();
            string Saved(Func<string, bool> expected)
            {
                var clock = Stopwatch.StartNew();
                Send(new { t = "key", k = "ctrl+s" });
                var text = ReadShared(file);
                while (!(text is not null && expected(text) && StaysSame(file, text)) && clock.ElapsedMilliseconds < 5000)
                {
                    Pump(50);
                    text = ReadShared(file);
                }

                savedMs.Add(clock.ElapsedMilliseconds);
                return text ?? "(busy)";
            }

            // Select all, copy, cut. Another program may read the clipboard right after a copy, and Notepad can't cut
            // while it does: the cut waits for that, and is pressed once.
            (string? Copied, bool Free, bool ClipboardChanged, string Left) CopyAndCut()
            {
                Send(new { t = "key", k = "ctrl+a" });
                Send(new { t = "key", k = "ctrl+c" });
                var text = backend.ReadClipboard().Text;
                var free = WaitForFreeClipboard();
                var number = GetClipboardSequenceNumber();
                Send(new { t = "key", k = "ctrl+x" });
                var changed = GetClipboardSequenceNumber() != number;
                return (text, free, changed, Saved(t => t.Length == 0));
            }

            Send(new { t = "key", k = "ctrl+a" });
            Send(new { t = "text", s = Italian });
            var typed = Saved(t => t == Italian);

            // Several times: once in a while is how a timing problem shows. Each round starts from the saved text.
            var rounds = new List<object>();
            var everyRound = true;
            for (var i = 0; i < CutRounds; i++)
            {
                var round = CopyAndCut();
                Send(new { t = "key", k = "ctrl+v" });
                var back = Saved(t => t == Italian);
                everyRound &= round.Copied == Italian && round.Left.Length == 0 && back == Italian;
                rounds.Add(new { free = round.Free, clipboardChanged = round.ClipboardChanged, left = round.Left.Length, back = back.Length });
            }

            var (copied, _, _, cut) = CopyAndCut();
            Send(new { t = "key", k = "ctrl+v" });
            Send(new { t = "key", k = "enter" });
            Send(new { t = "key", k = "ctrl+v" });
            var pasted = Saved(t => t.Replace("\r\n", "\n") == Italian + "\n" + Italian);
            Send(new { t = "key", k = "ctrl+z" });
            var undone = Saved(t => t != pasted);

            // Sticky Ctrl on the phone, then "a" on its keyboard: select all; the next text replaces everything.
            Send(new { t = "char", c = "a", m = new[] { "ctrl" } });
            Send(new { t = "text", s = "abc" });
            Send(new { t = "key", k = "left" });
            Send(new { t = "key", k = "backspace" });
            Send(new { t = "key", k = "delete" });
            var edited = Saved(t => t == "a");
            Send(new { t = "key", k = "alt+f4" }, 300);
            until = DateTime.UtcNow.AddSeconds(5);
            while (backend.Windows().Any(w => w.Id == window.Id) && DateTime.UtcNow < until)
            {
                Pump(100);
            }

            return new
            {
                ran = true,
                front,
                typed,
                typedRight = typed == Italian,
                copiedRight = copied == Italian,
                cut,
                cutLeftNothing = cut.Length == 0,
                cutEveryRound = everyRound,
                rounds,
                savedMs,
                pasted,
                pastedTwice = pasted.Replace("\r\n", "\n") == Italian + "\n" + Italian,
                undone,
                undoChanged = undone != pasted,
                edited,
                editedRight = edited == "a",
                closed = backend.Windows().All(w => w.Id != window.Id),
                heldAfter = HeldModifiers(),
                log,
            };
        }
        finally
        {
            try
            {
                if (notepad is { HasExited: false })
                {
                    notepad.Kill();
                }
            }
            catch (InvalidOperationException)
            {
                // Notepad handed over to another process and ended.
            }

            notepad?.Dispose();
            Pump(200);
            try
            {
                Directory.Delete(folder, true);
            }
            catch (IOException)
            {
                // Notepad may still have it open.
            }
        }
    }

    /// <summary>What is in the file now (null: Notepad is busy with it).</summary>
    private static string? ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Not halfway through a save, when the file may be empty for a moment.</summary>
    private static bool StaysSame(string file, string text)
    {
        Pump(100);
        return ReadShared(file) == text;
    }

    /// <summary>Until no other program has had the clipboard open for 300 ms (false: not within 5 s).</summary>
    private static bool WaitForFreeClipboard()
    {
        var clock = Stopwatch.StartNew();
        long freeSince = 0;
        while (clock.ElapsedMilliseconds < 5000)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                CloseClipboard();
                if (clock.ElapsedMilliseconds - freeSince >= 300)
                {
                    return true;
                }
            }
            else
            {
                freeSince = clock.ElapsedMilliseconds;
            }

            Pump(20);
        }

        return false;
    }

    /// <summary>Modifier keys Windows reads as down now (none should be).</summary>
    internal static IReadOnlyList<string> HeldModifiers() =>
        new ushort[] { KeyCombos.Control, KeyCombos.Shift, KeyCombos.Alt, KeyCombos.Win }
            .Where(k => (GetAsyncKeyState(k) & 0x8000) != 0).Select(KeyCombos.ModifierName).ToList();

    /// <summary>Runs something on another thread (like a phone's command) while this thread's windows keep answering.</summary>
    private static T WhilePumping<T>(Func<T> work)
    {
        var task = Task.Run(work);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < until)
        {
            Pump(20);
        }

        return task.IsCompleted ? task.GetAwaiter().GetResult() : throw new TimeoutException("no answer within 10 s");
    }

    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        var thread = new Thread(() => result = work());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static void Pump(int milliseconds)
    {
        var until = Stopwatch.GetTimestamp() + (long)(milliseconds / 1000.0 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < until)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();
}
