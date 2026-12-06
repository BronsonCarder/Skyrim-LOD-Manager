using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;

namespace LODManager.Core;

public enum NativeAction { StartTexGen, AcceptDynOptions, SaveDynAndExit }
public sealed record NativeWindow(nint Handle, nint Parent, int Pid, string ClassName,
    string Title, bool Visible, bool Enabled);
public sealed record NativeSnapshot(int Pid, bool Complete, ImmutableArray<NativeWindow> Windows);
public sealed record ControlCandidate(NativeAction Action, nint Handle, nint Container);
public sealed record NativeAssessment(ModalState Modal, ControlCandidate? Candidate, string Reason);

// Read-only recognition of the observed English-language Alpha-211 controls.
// A candidate is NOT permission to dispatch. No SendMessage(BM_CLICK), keyboard,
// mouse, or foreground-window automation is implemented by this component.
public static class NativeControlRecognition
{
    public const string Alpha211Version = "3.0.0.211";

    public static NativeAssessment Assess(ToolKind kind, string fileVersion, NativeSnapshot snapshot)
    {
        if (!snapshot.Complete || snapshot.Pid <= 0 ||
            snapshot.Windows.Any(w => w.Pid != snapshot.Pid || w.Handle == 0) ||
            snapshot.Windows.Select(w => w.Handle).Distinct().Count() != snapshot.Windows.Length)
            return Unknown("Incomplete or inconsistent process/window snapshot.");
        if (kind is not (ToolKind.TexGen or ToolKind.DynDOLOD))
            return Unknown("No validated control rules for this tool.");
        if (fileVersion != Alpha211Version)
            return Unknown("Control rules are not validated for this version.");

        var visible = snapshot.Windows.Where(w => w.Visible).ToArray();
        var main = visible.Where(w => w.ClassName == "TfrmMain").ToArray();
        if (main.Length != 1) return Unknown("Main window missing or ambiguous.");
        var dialogs = visible.Where(w => w.ClassName == "#32770").ToArray();
        var options = visible.Where(w => w.ClassName is "TfrmTexGen" or "TfrmDynDOLODAdvanced").ToArray();
        if (visible.Any(w => w.Parent == 0 && w.ClassName is not ("TfrmMain" or "TfrmTexGen" or "TfrmDynDOLODAdvanced" or "#32770")))
            return Unknown("Unrecognized visible top-level window.");

        // Completion/fatal dialogs take precedence over stale options and main titles.
        if (dialogs.Length > 0)
        {
            if (dialogs.Length != 1 || !DescendsFrom(dialogs[0], main[0].Handle, snapshot))
                return Unknown("Dialog ownership ambiguous.");
            var dialog = dialogs[0];
            if (!dialog.Enabled) return Unknown("Dialog is disabled.");
            var buttons = visible.Where(w => w.ClassName == "Button" &&
                DescendsFrom(w, dialog.Handle, snapshot)).ToArray();
            if (kind == ToolKind.DynDOLOD && ExactButtons(buttons,
                "Save and Exit", "Save, Zip and Exit", "Exit DynDOLOD", "Check log"))
            {
                var save = buttons.Single(w => w.Title == "Save and Exit");
                if (!save.Enabled) return Unknown("Save-only control disabled.");
                return new(ModalState.Completion, new(NativeAction.SaveDynAndExit, save.Handle, dialog.Handle),
                    "Observed save-only candidate; require independent log evidence and live validation.");
            }
            // This matches the captured error-dialog button layout. A lone Exit
            // button is not sufficient to diagnose the cause or authorize an exit.
            if (kind == ToolKind.DynDOLOD && ExactButtons(buttons, "Exit DynDOLOD"))
                return new(ModalState.Fatal, null, "Error-dialog layout observed; inspect log and dialog detail.");
            return Unknown("Unrecognized dialog button layout; no native action.");
        }
        if (options.Length > 0)
        {
            if (options.Length != 1 || !options[0].Enabled)
                return Unknown("Options window ambiguous or disabled.");
            string expectedClass = kind == ToolKind.TexGen ? "TfrmTexGen" : "TfrmDynDOLODAdvanced";
            string expectedTitle = kind == ToolKind.TexGen ? "TexGen Options" : "DynDOLOD Advanced";
            string expectedButton = kind == ToolKind.TexGen ? "Start" : "OK";
            var container = options[0];
            if (container.ClassName != expectedClass || container.Title != expectedTitle)
                return Unknown("Unexpected options window.");
            var matches = visible.Where(w => w.ClassName == "TButton" && w.Title == expectedButton &&
                DescendsFrom(w, container.Handle, snapshot)).ToArray();
            if (matches.Length != 1 || !matches[0].Enabled)
                return Unknown("Start control missing, duplicated, or disabled.");
            return new(ModalState.Options, new(kind == ToolKind.TexGen ? NativeAction.StartTexGen :
                NativeAction.AcceptDynOptions, matches[0].Handle, container.Handle),
                "Options candidate only; verify settings and operation checkpoint.");
        }
        return new(ModalState.None, null, "No recognized visible modal.");
    }

    private static NativeAssessment Unknown(string reason) => new(ModalState.Unknown, null, reason);

    private static bool ExactButtons(NativeWindow[] buttons, params string[] labels) =>
        buttons.Select(w => w.Title).OrderBy(x => x, StringComparer.Ordinal)
            .SequenceEqual(labels.OrderBy(x => x, StringComparer.Ordinal));

    private static bool DescendsFrom(NativeWindow window, nint ancestor, NativeSnapshot snapshot)
    {
        var seen = new HashSet<nint>();
        nint parent = window.Parent;
        while (parent != 0 && seen.Add(parent))
        {
            if (parent == ancestor) return true;
            var next = snapshot.Windows.FirstOrDefault(w => w.Handle == parent);
            if (next is null) return false;
            parent = next.Parent;
        }
        return false;
    }
}

// Windows-only observation. Native text reads are bounded; any timeout or
// disappearing window marks the snapshot incomplete. Never query another PID's
// controls for text. Text may be unavailable for custom/accessibility controls.
public static class NativeWindowProbe
{
    private const uint WM_GETTEXT = 0x000D;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SMTO_BLOCK = 0x0001;
    private delegate bool EnumProc(nint hwnd, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumProc callback, nint param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, EnumProc callback, nint param);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder text, int maximum);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeout(nint hwnd, uint msg, nuint wParam,
        StringBuilder lParam, uint flags, uint timeout, out nuint result);

    public static NativeSnapshot Capture(OwnedFrontend owner, int maxWindows = 2000)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Win32 observation only.");
        if (maxWindows < 1 || maxWindows > 10000) throw new ArgumentOutOfRangeException(nameof(maxWindows));
        if (!owner.VerifyAlive()) return new(owner.Pid, false, []);
        var handles = new HashSet<nint>();
        bool complete = true;
        EnumProc child = (h, _) => Collect(h);
        EnumProc top = (h, _) =>
        {
            if (!Owns(h)) return true;
            if (!Collect(h)) return false;
            EnumChildWindows(h, child, 0);
            return complete;
        };
        if (!EnumWindows(top, 0)) complete = false;
        var windows = ImmutableArray.CreateBuilder<NativeWindow>();
        foreach (var h in handles)
        {
            if (!Owns(h)) { complete = false; continue; }
            var cls = new StringBuilder(256);
            if (GetClassName(h, cls, cls.Capacity) == 0) { complete = false; continue; }
            bool visible = IsWindowVisible(h);
            string title = "";
            // Only text needed for recognition: do not read editable fields or huge
            // log memo contents. Unknown dialogs still become Unknown.
            if (visible && cls.ToString() is "TfrmMain" or "TfrmTexGen" or "TfrmDynDOLODAdvanced" or "#32770" or "Button" or "TButton")
            {
                var text = new StringBuilder(2048);
                if (SendMessageTimeout(h, WM_GETTEXT, (nuint)text.Capacity, text,
                    SMTO_ABORTIFHUNG | SMTO_BLOCK, 100, out var copied) == 0 || copied >= (nuint)(text.Capacity - 1))
                    complete = false;
                else title = text.ToString();
            }
            var parent = GetParent(h);
            if (!Owns(h)) { complete = false; continue; }
            windows.Add(new(h, parent, owner.Pid, cls.ToString(), title, visible, IsWindowEnabled(h)));
        }
        return new(owner.Pid, complete && owner.VerifyAlive(), windows.ToImmutable());

        bool Owns(nint h) => GetWindowThreadProcessId(h, out uint pid) != 0 && pid == (uint)owner.Pid;
        bool Collect(nint h)
        {
            if (!Owns(h)) return true;
            if (handles.Count >= maxWindows && !handles.Contains(h)) { complete = false; return false; }
            handles.Add(h);
            return true;
        }
    }
}
