using System.Runtime.InteropServices;
using LLMAutocorrect.Input;
using LLMAutocorrect.Windows;
using Forms = System.Windows.Forms;

internal static class ProtectedTypingSmoke
{
    internal static int Run(bool waitForStart, bool browserMode = false)
    {
        // The production WPF app marshals clipboard calls onto its STA
        // dispatcher. This console fixture needs its own STA automation thread.
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            Exception? failure = null;
            var result = 1;
            var worker = new Thread(() =>
            {
                try { result = Run(waitForStart, browserMode); } catch (Exception ex) { failure = ex; }
            });
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start(); worker.Join();
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return result;
        }
        Forms.Form? form = null;
        Forms.RichTextBox? editor = null;
        Forms.TextBox? other = null;
        using var ready = new ManualResetEventSlim();
        using var start = new ManualResetEventSlim(!waitForStart);
        Exception? error = null;
        var clock = new InputVersionClock();
        var physical = new PhysicalKeyState();
        var protection = new TypingProtection();
        var service = new SendInputService(physical, protection, clock);
        var ui = new Thread(() =>
        {
            try
            {
                // Run clipboard calls on a pumping STA, just like the tray app.
                // A console STA alone doesn't dispatch delayed OLE clipboard callbacks.
                var application = new System.Windows.Application
                {
                    ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                };
                form = new Forms.Form { Text = "Spellchecker isolated typing protection test", Width = 700, Height = 300 };
                editor = new Forms.RichTextBox { Dock = Forms.DockStyle.Fill };
                other = new Forms.TextBox { Dock = Forms.DockStyle.Bottom, Text = "OTHER FIELD MUST NOT CHANGE" };
                form.Controls.Add(editor); form.Controls.Add(other);
                if (waitForStart)
                {
                    var button = new Forms.Button { Text = "Start isolated typing test", Dock = Forms.DockStyle.Top };
                    button.Click += (_, _) => { button.Enabled = false; editor.Focus(); start.Set(); };
                    form.Controls.Add(button);
                }
                protection.OnHookThread = action => form.Invoke(action);
                using var hook = new GlobalKeyboardHook(clock, physical, protection);
                hook.Start();
                form.Shown += (_, _) => { form.Activate(); editor.Focus(); ready.Set(); };
                Forms.Application.Run(form);
                application.Shutdown();
            }
            catch (Exception ex) { error = ex; ready.Set(); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test editor did not open.");
        if (error is not null) throw error;
        try
        {
            if (browserMode) return RunBrowser(service, protection);
            if (!start.Wait(TimeSpan.FromSeconds(120))) throw new TimeoutException("Isolated typing test was not started.");
            if (form is null || editor is null || other is null) throw new InvalidOperationException("Missing test editor.");
            var window = (IntPtr)form.Invoke(new Func<IntPtr>(() => form.Handle));
            var timings = new List<long>();
            void Setup(string text, int caret)
            {
                form.Invoke(() => { editor.Text = text; editor.SelectionStart = caret; editor.SelectionLength = 0; form.Activate(); editor.Focus(); });
                Thread.Sleep(80);
                if (NativeMethods.GetForegroundWindow() != window)
                    throw new InvalidOperationException("Windows denied focus to the isolated test editor; no keys were sent.");
            }
            string Text() => ((string)form.Invoke(new Func<string>(() => editor.Text))).Replace("\r\n", "\n", StringComparison.Ordinal);
            void Equal<T>(T expected, T actual)
            { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Protected smoke mismatch: expected={expected}, actual={actual}; diagnostic={service.LastFailureDiagnostic}"); }
            void QueueKeys()
            {
                if (NativeMethods.GetForegroundWindow() != window) throw new InvalidOperationException("Test lost focus before input.");
                SendForeign([Unicode('x'), Unicode('x', true), Virtual(NativeMethods.VkBack), Virtual(NativeMethods.VkBack, true),
                    Unicode('y'), Unicode('y', true), Virtual(NativeMethods.VkReturn), Virtual(NativeMethods.VkReturn, true), Unicode('z'), Unicode('z', true)]);
            }
            for (var iteration = 0; iteration < 10; iteration++)
            {
                const string original = "I recieved email", prefix = "Earlier recieved. ", suffix = " | existing end";
                Setup(prefix + original + suffix, prefix.Length + original.Length);
                var anchor = service.CaptureAnchor(original) ?? throw new InvalidOperationException("Could not anchor the original synthetic passage.");
                var tail = iteration % 2 == 0 ? " and will reply tomorrow" : "\nAnother line";
                form.Invoke(() => editor.SelectedText = tail);
                service.ProtectedSelectionConfirmed = QueueKeys;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                if (!service.ReplaceAnchoredText(anchor, "I received email", tail, () => true))
                    throw new InvalidOperationException("Protected replacement failed: " + service.LastFailureDiagnostic);
                timer.Stop(); timings.Add(timer.ElapsedMilliseconds);
                Thread.Sleep(80);
                var beforeCaret = prefix + "I received email" + tail + "y\nz";
                Equal(beforeCaret + suffix, Text());
                Equal(beforeCaret.Length, (int)form.Invoke(new Func<int>(() => editor.SelectionStart)));
                Equal(0, (int)form.Invoke(new Func<int>(() => editor.SelectionLength)));
                Equal(false, protection.HasRecovery);
            }
            Setup("this needs corection", "this needs corection".Length);
            var failedAnchor = service.CaptureAnchor("this needs corection")!;
            var pasteAttempts = 0;
            service.ProtectedPaste = (_, _) => { pasteAttempts++; return false; };
            service.ProtectedSelectionConfirmed = QueueKeys;
            Equal(TextReplacementResult.PasteFailed,
                service.ReplaceAnchoredTextDetailed(failedAnchor, "this needs correction", "", () => true, out var pasteFailure));
            Equal(false, SendInputService.CanSafelyRetry("", pasteFailure));
            Thread.Sleep(80);
            Equal("this needs corectiony\nz", Text()); Equal(1, pasteAttempts); Equal(false, protection.HasRecovery);
            service.ProtectedPaste = null;
            Setup("this needs corection", "this needs corection".Length);
            var focusAnchor = service.CaptureAnchor("this needs corection")!;
            service.ProtectedSelectionConfirmed = () => { QueueKeys(); form.Invoke(() => other.Focus()); };
            Equal(false, service.ReplaceAnchoredText(focusAnchor, "this needs correction", "", () => true));
            Equal("this needs corection", Text());
            Equal("OTHER FIELD MUST NOT CHANGE", (string)form.Invoke(new Func<string>(() => other.Text)));
            var pending = protection.GetRecovery();
            Equal("y" + Environment.NewLine + "z", pending.Text);

            Setup("this needs corection", "this needs corection".Length);
            var nextAnchor = service.CaptureAnchor("this needs corection")!;
            service.ProtectedSelectionConfirmed = QueueKeys;
            physical.KeyDown(0x41);
            try
            {
                Equal(TextReplacementResult.KeysHeld,
                    service.ReplaceAnchoredTextDetailed(nextAnchor, "this needs correction", "", () => true, out var keyFailure));
                Equal(true, keyFailure.Contains("stage=protected-keys-held", StringComparison.Ordinal));
                Equal("this needs corection", Text());
            }
            finally { physical.KeyUp(0x41); }
            Equal(TextReplacementResult.Applied,
                service.ReplaceAnchoredTextDetailed(nextAnchor, "this needs correction", "", () => true, out _));
            Thread.Sleep(80);
            Equal("this needs correctiony\nz", Text());
            Equal(pending, protection.GetRecovery());

            const string duplicate = "corection, then corection";
            Setup(duplicate, duplicate.Length);
            var duplicateAnchor = service.CaptureAnchor("corection")!;
            service.ProtectedSelectionConfirmed = () => form.Invoke(() => editor.Select(0, "corection".Length));
            Equal(TextReplacementResult.SelectionUnavailable,
                service.ReplaceAnchoredTextDetailed(duplicateAnchor, "correction", "", () => true, out var wrongSelection));
            Equal(true, SendInputService.FailureOccurredBeforeMutation(wrongSelection));
            Equal(duplicate, Text());
            Equal(duplicate.Length, (int)form.Invoke(new Func<int>(() => editor.SelectionStart)));
            Equal(pending, protection.GetRecovery());

            Setup(duplicate, duplicate.Length);
            form.Invoke(() => editor.Select(0, "corection".Length));
            var selectedEditor = System.Windows.Automation.AutomationElement.FocusedElement!;
            var selectedPattern = (System.Windows.Automation.TextPattern)selectedEditor.GetCurrentPattern(
                System.Windows.Automation.TextPattern.Pattern);
            service.ProtectedSelectionConfirmed = null;
            Equal(TextReplacementResult.Applied, service.ReplaceTextRangeDetailed(selectedEditor,
                selectedPattern.GetSelection().Single(), "corection", "correction", () => true, out _));
            Equal("correction, then corection", Text());
            Equal(pending, protection.GetRecovery());

            Console.WriteLine($"PROTECTED_TYPING_PASS 10 continued-typing replacements; failed paste restored caret; focus change retained keys; automatic and manual corrections succeeded with recovery pending; held keys and wrong identical selection stopped before paste; median={timings.Order().ElementAt(timings.Count / 2)}ms max={timings.Max()}ms.");
            return 0;
        }
        finally { form?.BeginInvoke(form.Close); ui.Join(TimeSpan.FromSeconds(5)); }
    }

    private static int RunBrowser(SendInputService service, TypingProtection protection)
    {
        const string original = "I recieved email", prefix = "Earlier recieved. ";
        var seed = prefix + original;
        EditorTextAnchor? anchor = null;
        var deadline = Environment.TickCount64 + 120_000;
        bool IsBrowserFixture()
        {
            var title = new System.Text.StringBuilder(200);
            NativeMethods.GetWindowText(NativeMethods.GetForegroundWindow(), title, title.Capacity);
            return title.ToString().StartsWith("Spellchecker isolated browser typing test", StringComparison.Ordinal);
        }
        Console.WriteLine("BROWSER_PROTECTED_READY: focus the editor on the local isolated browser test page.");
        while (Environment.TickCount64 < deadline)
        {
            if (IsBrowserFixture())
            {
                anchor = service.CaptureAnchor(original);
                if (anchor is not null && anchor.Text.Before("") == seed) break;
            }
            Thread.Sleep(100);
        }
        if (anchor is null || anchor.Text.Before("") != seed) throw new TimeoutException("Isolated browser editor did not become ready.");
        var prior = protection.TryBegin(() => true, out _)!;
        protection.Capture(new(0x41, 0, 0, false, 'a', false, false, false));
        protection.Finish(prior, () => false);
        var pending = protection.GetRecovery();
        var samples = new List<long>();
        string Read() => anchor!.Pattern.DocumentRange.GetText(-1).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        void Check(bool valid, string reason) { if (!valid) throw new InvalidOperationException(reason + "; " + service.LastFailureDiagnostic); }
        bool Current() => NativeMethods.GetForegroundWindow() == anchor!.Window && IsBrowserFixture();
        void QueueKeys()
        {
            Check(Current(), "Browser test lost focus before synthetic queued keys");
            SendForeign([Unicode('x'), Unicode('x', true), Virtual(NativeMethods.VkBack), Virtual(NativeMethods.VkBack, true),
                Unicode('y'), Unicode('y', true), Virtual(NativeMethods.VkReturn), Virtual(NativeMethods.VkReturn, true), Unicode('z'), Unicode('z', true)]);
        }
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var tail = iteration % 2 == 0 ? " and will reply tomorrow" : "\nAnother line";
            Check(Current(), "Browser test lost focus before synthetic continuation");
            SendForeign(tail.SelectMany(character => character == '\n'
                ? new[] { Virtual(NativeMethods.VkReturn), Virtual(NativeMethods.VkReturn, true) }
                : new[] { Unicode(character), Unicode(character, true) }).ToArray());
            var settle = Environment.TickCount64 + 500;
            while (Read() != seed + tail && Environment.TickCount64 < settle) Thread.Sleep(10);
            Check(Read() == seed + tail, "Browser continuation did not settle");
            service.ProtectedSelectionConfirmed = QueueKeys;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Check(service.ReplaceAnchoredText(anchor, "I received email", tail, Current), "Browser protected replacement failed");
            timer.Stop(); samples.Add(timer.ElapsedMilliseconds);
            var expected = prefix + "I received email" + tail + "y\nz";
            settle = Environment.TickCount64 + 500;
            while (Read() != expected && Environment.TickCount64 < settle) Thread.Sleep(10);
            Check(Read() == expected, "Browser replacement/replay did not preserve the complete expected document");
            Check(pending == protection.GetRecovery(), "Browser replay disturbed the existing recovery");
            service.ProtectedSelectionConfirmed = null;
            var reset = service.CaptureAnchor(expected);
            Check(reset is not null, "Browser caret was not restored after replay");
            Check(service.ReplaceAnchoredText(reset!, seed, "", Current), "Browser fixture reset failed");
            anchor = service.CaptureAnchor(original) ?? throw new InvalidOperationException("Browser original range was not available for the next iteration");
        }
        Console.WriteLine($"BROWSER_PROTECTED_PASS 4 real browser corrections preserved prior recovery, new typing, Enter, Backspace, duplicate-word prefix and caret; median={samples.Order().ElementAt(2)}ms max={samples.Max()}ms.");
        return 0;
    }

    private static NativeMethods.Input Unicode(char character, bool up = false) => new()
    {
        Type = NativeMethods.InputKeyboard,
        Keyboard = new() { ScanCode = character, Flags = NativeMethods.KeyeventfUnicode | (up ? NativeMethods.KeyeventfKeyup : 0), ExtraInfo = new UIntPtr(0x12345) }
    };
    private static NativeMethods.Input Virtual(int key, bool up = false) => new()
    {
        Type = NativeMethods.InputKeyboard,
        Keyboard = new() { VirtualKey = (ushort)key, Flags = up ? NativeMethods.KeyeventfKeyup : 0, ExtraInfo = new UIntPtr(0x12345) }
    };
    private static unsafe void SendForeign(NativeMethods.Input[] inputs)
    {
        fixed (NativeMethods.Input* pointer = inputs)
            if (NativeMethods.SendInput((uint)inputs.Length, pointer, Marshal.SizeOf<NativeMethods.Input>()) != inputs.Length)
                throw new InvalidOperationException("Windows denied synthetic input to the isolated test editor.");
    }
}
