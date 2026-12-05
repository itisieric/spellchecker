using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using LLMAutocorrect.Input;

namespace LLMAutocorrect.Windows;

internal sealed record EditorTextAnchor(AutomationElement Element, TextPattern Pattern, string EditorId,
    IntPtr Window, AnchoredText Text);

public sealed partial class SendInputService
{
    private readonly object _mutationGate = new();
    internal Action? ProtectedSelectionConfirmed { get; set; }
    internal Func<IntPtr, bool, bool>? ProtectedPaste { get; set; }

    internal EditorTextAnchor? CaptureAnchor(string original)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null || focused.Current.IsPassword) return null;
            foreach (var element in ReplacementCandidates(focused))
            {
                if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var raw) || raw is not TextPattern pattern) continue;
                var selections = pattern.GetSelection();
                if (selections.Length != 1 || !IsCollapsed(selections[0])) continue;
                var range = selections[0].Clone();
                var expected = NormalizeNewlines(original);
                if (range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -expected.Length) != -expected.Length ||
                    !IsEditorEquivalent(expected, NormalizeNewlines(range.GetText(-1)))) continue;
                var anchor = CaptureAnchor(element, pattern, range);
                if (anchor is not null) return anchor;
            }
        }
        catch (Exception ex) when (IsEditorFailure(ex)) { }
        return null;
    }

    private static EditorTextAnchor? CaptureAnchor(AutomationElement element, TextPattern pattern, TextPatternRange range)
    {
        if (element.Current.IsPassword) return null;
        var document = pattern.DocumentRange;
        var before = NormalizeNewlines(document.GetText(20_001));
        if (before.Length > 20_000) return null;
        var prefix = document.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
        var suffix = document.Clone();
        suffix.MoveEndpointByRange(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End);
        var text = new AnchoredText(NormalizeNewlines(prefix.GetText(-1)), NormalizeNewlines(range.GetText(-1)),
            NormalizeNewlines(suffix.GetText(-1)));
        if (!text.Matches(before, string.Empty)) return null;
        return new(element, pattern, string.Join('.', element.GetRuntimeId()), NativeMethods.GetForegroundWindow(), text);
    }

    internal bool ReplaceAnchoredText(EditorTextAnchor anchor, string replacement, string continuation,
        Func<bool> canCommit)
        => ReplaceAnchoredTextDetailed(anchor, replacement, continuation, canCommit, out _) == TextReplacementResult.Applied;

    internal TextReplacementResult ReplaceAnchoredTextDetailed(EditorTextAnchor anchor, string replacement, string continuation,
        Func<bool> canCommit, out string diagnostic, Action? onApplied = null, bool requireTrackedCaret = true)
    {
        var protection = _typingProtection;
        if (protection is null)
        {
            diagnostic = "stage=protected-input-not-configured mutationAttempted=False";
            Volatile.Write(ref _lastFailureDiagnostic, diagnostic);
            return TextReplacementResult.EditorUnavailable;
        }
        if (!Monitor.TryEnter(_mutationGate))
        {
            diagnostic = "stage=protected-editor-busy mutationAttempted=False";
            Volatile.Write(ref _lastFailureDiagnostic, diagnostic);
            return TextReplacementResult.InputBusy;
        }
        ClipboardSnapshot? clipboard = null;
        TypingProtection.Session? session = null;
        var applied = false;
        var destinationConfirmed = false;
        var attempted = false;
        var selectedByUs = false;
        var failure = TextReplacementResult.Stale;
        var detail = "stage=protected-preflight-stale";
        var started = Environment.TickCount64;
        var releaseVersion = 0L;
        var text = anchor.Text;
        replacement = NormalizeNewlines(replacement);
        continuation = NormalizeNewlines(continuation);

        void Fail(TextReplacementResult result, string stage) => (failure, detail) = (result, stage);

        void Mutate()
        {
            if (!canCommit() || !AnchorFocused(anchor)) return;
            if (_physicalKeys.AnyPressed)
            { Fail(TextReplacementResult.KeysHeld, "stage=protected-keys-held"); return; }
            // Clipboard preparation is deliberately outside the keyboard hold.
            if (!TryPrepareClipboard(replacement, out clipboard, out var clipboardDetail))
            { Fail(TextReplacementResult.ClipboardUnavailable, "stage=clipboard-unavailable " + clipboardDetail); return; }
            session = protection.TryBegin(() => !_physicalKeys.AnyPressed, out var block);
            if (session is null)
            {
                if (block == TypingProtectionBlock.KeysHeld)
                    Fail(TextReplacementResult.KeysHeld, "stage=protected-keys-held");
                else Fail(TextReplacementResult.InputBusy, "stage=protected-input-busy");
                return;
            }
            Interlocked.Exchange(ref _isInjecting, 1);
            bool Current() => session.CanContinue && canCommit() && AnchorFocused(anchor);
            if (!Current()) return;
            if (!text.Matches(ReadDocument(anchor.Pattern), continuation))
            { Fail(TextReplacementResult.TextChanged, "stage=protected-original-text-mismatch"); return; }
            var selections = anchor.Pattern.GetSelection();
            if (requireTrackedCaret && (selections.Length != 1 || !IsCollapsed(selections[0]) ||
                !CaretHasPrefix(anchor.Pattern, selections[0], text.CaretBefore(continuation))))
            { Fail(TextReplacementResult.Stale, "stage=protected-caret-changed"); return; }
            var range = RangeAt(anchor.Pattern, text.Prefix, text.Original);
            if (range is null)
            { Fail(TextReplacementResult.RangeUnavailable, "stage=protected-range-unavailable"); return; }
            if (!Current()) return;
            var documentGuard = new DocumentMutationGuard(anchor.Element, anchor.Pattern, text.Before(continuation),
                text.After(replacement, continuation));
            selectedByUs = true;
            if (!SelectRangeAndConfirm(anchor.Element, anchor.Pattern, range, text.Original, Current, false,
                    out var selectionDetail, exactPrefix: text.Prefix))
            {
                Fail(Current() ? TextReplacementResult.SelectionUnavailable : TextReplacementResult.Stale, selectionDetail);
                return;
            }
            ProtectedSelectionConfirmed?.Invoke();
            var handle = GetFocusedHandle(anchor.Element);
            var native = IsNativeEditHandle(handle);
            if (!Current()) { Fail(TextReplacementResult.Stale, "stage=protected-pre-paste-stale"); return; }
            if (!DocumentTextEquals(anchor.Pattern, documentGuard.Before))
            { Fail(TextReplacementResult.TextChanged, "stage=protected-original-text-mismatch"); return; }
            if (!SelectionMatches(anchor.Pattern, text.Original, text.Prefix))
            { Fail(TextReplacementResult.SelectionUnavailable, "stage=protected-selection-changed"); return; }
            if (!Current()) { Fail(TextReplacementResult.Stale, "stage=protected-pre-paste-stale"); return; }
            attempted = true;
            // One paste only. Never repeat a possibly accepted paste while typing
            // is held; verification/rollback decides what happened instead.
            _ = ProtectedPaste is not null ? ProtectedPaste(handle, native) : native
                ? handle != IntPtr.Zero && SendPaste(handle) : SendPasteShortcut();
            var deadline = Environment.TickCount64 + 250;
            do
            {
                if (DocumentTextEquals(anchor.Pattern, documentGuard.Expected)) { applied = true; break; }
                if (!canCommit() || !AnchorFocused(anchor) || Environment.TickCount64 >= deadline) break;
                Thread.Sleep(10);
            } while (true);
            if (!applied)
            {
                // Recheck once before undo; a delayed successful paste must not be
                // duplicated or undone merely because the send call returned early.
                if (DocumentTextEquals(anchor.Pattern, documentGuard.Expected)) applied = true;
                else if (canCommit() && AnchorFocused(anchor))
                    selectionDetail += " " + TryRollbackUnexpectedDocumentMutation(documentGuard,
                        () => canCommit() && AnchorFocused(anchor), range);
            }
            Fail(TextReplacementResult.PasteFailed, (applied ? "stage=protected-applied" : "stage=protected-paste-unconfirmed") +
                " " + selectionDetail);
        }
        try { Mutate(); }
        catch (Exception ex) when (IsEditorFailure(ex))
        {
            Fail(attempted ? TextReplacementResult.PasteFailed : TextReplacementResult.EditorUnavailable,
                $"stage=protected-exception type={ex.GetType().Name}");
        }
        finally
        {
            try
            {
                if (session is not null)
                {
                    // Do not restore an old caret after a mouse click/focus change.
                    // A deadline stops mutation, not this narrowly checked cleanup.
                    try
                    {
                        if (!session.PointerChanged && canCommit() && AnchorFocused(anchor))
                        {
                            if (attempted && DocumentTextEquals(anchor.Pattern, text.After(replacement, continuation))) applied = true;
                            var expected = applied ? text.After(replacement, continuation) : text.Before(continuation);
                            if (DocumentTextEquals(anchor.Pattern, expected))
                            {
                                var caretPrefix = applied ? text.CaretAfter(replacement, continuation) : text.CaretBefore(continuation);
                                destinationConfirmed = selectedByUs
                                    ? RestoreAnchoredCaret(anchor.Pattern, caretPrefix,
                                        () => !session.PointerChanged && canCommit() && AnchorFocused(anchor))
                                    : CaretIsAt(anchor.Pattern, caretPrefix);
                            }
                        }
                    }
                    catch (Exception ex) when (IsEditorFailure(ex)) { destinationConfirmed = false; }
                    if (applied) onApplied?.Invoke();
                    if (clipboard is not null)
                    {
                        TryRestoreClipboard(clipboard, replacement);
                        clipboard = null;
                    }
                    releaseVersion = _inputClock?.Current ?? 0;
                    // UIA work is over before dispatching to the hook thread. That
                    // thread only checks cheap HWND/version guards and sends a batch.
                    var replaySafe = destinationConfirmed && AnchorFocused(anchor) &&
                        DocumentTextEquals(anchor.Pattern, applied ? text.After(replacement, continuation) : text.Before(continuation)) &&
                        CaretIsAt(anchor.Pattern, applied ? text.CaretAfter(replacement, continuation) : text.CaretBefore(continuation));
                    detail += $" caretConfirmed={destinationConfirmed} heldEvents={session.Keys.Count} " +
                        $"protectedMs={Environment.TickCount64 - started}";
                    protection.Finish(session, () => replaySafe &&
                        NativeMethods.GetForegroundWindow() == anchor.Window &&
                        (_inputClock is null || _inputClock.Current == releaseVersion));
                }
            }
            catch (Exception ex)
            {
                detail += $" cleanupFailure={ex.GetType().Name}";
                if (session is not null) protection.RetainAfterCleanupFailure(session);
            }
            finally
            {
                try { if (clipboard is not null) TryRestoreClipboard(clipboard, replacement); }
                finally
                {
                    diagnostic = $"{detail} mutationAttempted={attempted}";
                    Volatile.Write(ref _lastFailureDiagnostic, diagnostic);
                    Interlocked.Exchange(ref _isInjecting, 0);
                    Monitor.Exit(_mutationGate);
                }
            }
        }
        return applied ? TextReplacementResult.Applied : failure;
    }

    private static bool AnchorFocused(EditorTextAnchor anchor)
    {
        try
        {
            if (NativeMethods.GetForegroundWindow() != anchor.Window || anchor.Element.Current.IsPassword ||
                string.Join('.', anchor.Element.GetRuntimeId()) != anchor.EditorId) return false;
            if (anchor.Element.TryGetCurrentPattern(ValuePattern.Pattern, out var rawValue) && rawValue is ValuePattern value &&
                value.Current.IsReadOnly) return false;
            var focused = AutomationElement.FocusedElement;
            return focused is not null && ReplacementCandidates(focused).Any(candidate =>
                string.Join('.', candidate.GetRuntimeId()) == anchor.EditorId);
        }
        catch (Exception ex) when (IsEditorFailure(ex)) { return false; }
    }

    private static string ReadDocument(TextPattern pattern) => NormalizeNewlines(pattern.DocumentRange.GetText(20_001));
    private static bool IsCollapsed(TextPatternRange range) => range.CompareEndpoints(
        TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) == 0;

    private static bool CaretHasPrefix(TextPattern pattern, TextPatternRange caret, string expected)
    {
        var prefix = pattern.DocumentRange.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, caret, TextPatternRangeEndpoint.Start);
        return NormalizeNewlines(prefix.GetText(-1)) == expected;
    }

    private static TextPatternRange? RangeAt(TextPattern pattern, string prefix, string original)
    {
        var range = pattern.DocumentRange.Clone();
        range.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
        if (prefix.Length != 0 && range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start,
                TextUnit.Character, prefix.Length) != prefix.Length) return null;
        if (!CaretHasPrefix(pattern, range, prefix)) return null;
        if (original.Length != 0 && range.MoveEndpointByUnit(TextPatternRangeEndpoint.End,
                TextUnit.Character, original.Length) != original.Length) return null;
        return NormalizeNewlines(range.GetText(-1)) == original ? range : null;
    }

    private static bool CaretIsAt(TextPattern pattern, string prefix)
    {
        var selections = pattern.GetSelection();
        return selections.Length == 1 && IsCollapsed(selections[0]) && CaretHasPrefix(pattern, selections[0], prefix);
    }

    private static bool RestoreAnchoredCaret(TextPattern pattern, string prefix, Func<bool> stillCurrent)
    {
        if (!stillCurrent()) return false;
        TextPatternRange? caret = null;
        // Most pastes leave the caret at the desired position. Avoid issuing a
        // new async selection in that case, while still checking it stays put.
        var deadline = Environment.TickCount64 + 180;
        var stableSince = Environment.TickCount64;
        do
        {
            if (!stillCurrent()) return false;
            if (CaretIsAt(pattern, prefix))
            {
                if (Environment.TickCount64 - stableSince >= 40) return true;
            }
            else
            {
                stableSince = Environment.TickCount64;
                caret ??= RangeAt(pattern, prefix, string.Empty);
                if (caret is null || !stillCurrent()) return false;
                caret.Select();
            }
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(10);
        } while (true);
    }

    private static bool IsEditorFailure(Exception ex) => ex is ElementNotAvailableException or InvalidOperationException or
        COMException or UnauthorizedAccessException or ArgumentException;
}
