using LLMAutocorrect.Correction;
using LLMAutocorrect.Input;
using LLMAutocorrect.Models;
using LLMAutocorrect.Windows;

internal static class TypingProtectionTests
{
    private static readonly WindowIdentity Window = new(new IntPtr(123), 42, "test.exe", "synthetic");
    private static TypingSnapshot Snapshot(string text, long version = 1) => new(version, Window, "editor", text, DateTimeOffset.UtcNow, true);
    private static HeldKey Key(int code, char? character = null, bool up = false, bool control = false) => new(code, (uint)code, 0, up, character, control, false, false);
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Typing protection invariant failed."); }
    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}."); }

    internal static void ContinuationSurvives()
    {
        var tracked = new TrackedCorrection(Snapshot("I recieved your email"));
        Check(tracked.TryContinuation(Snapshot("I recieved your email and will reply tomorrow", 2), out var tail));
        Equal(" and will reply tomorrow", tail);
        Check(tracked.TryContinuation(Snapshot("I recieved your email\nAnother line", 3), out tail));
        Equal("\nAnother line", tail);
    }
    internal static void OriginalEditsInvalidate()
    {
        foreach (var changed in new[] { "I recieved your emai", "I received your email", "other text" })
        {
            var tracked = new TrackedCorrection(Snapshot("I recieved your email"));
            Check(!tracked.Observe(Snapshot(changed, 2)));
            Check(!tracked.Observe(Snapshot("I recieved your email", 3)));
        }
        Check(!new TrackedCorrection(Snapshot("word")).Observe(Snapshot("word later") with { Window = Window with { ProcessId = 43 } }));
        Check(!new TrackedCorrection(Snapshot("word")).Observe(Snapshot("word later") with { IsSynchronized = false }));
    }
    internal static void BackspaceInContinuationSurvives()
    {
        var tracked = new TrackedCorrection(Snapshot("original"));
        Check(tracked.Observe(Snapshot("original new", 2)));
        Check(tracked.TryContinuation(Snapshot("original ne", 3), out var tail));
        Equal(" ne", tail);
        Check(tracked.Observe(Snapshot("original", 4)));
        Check(!tracked.Observe(Snapshot("origina", 5)));
    }
    internal static void ExactDocumentAnchor()
    {
        var anchor = new AnchoredText("earlier recieved. ", "I recieved email", "\nexisting paragraph");
        const string tail = " and replied\n";
        Equal("earlier recieved. I received email and replied\n\nexisting paragraph", anchor.After("I received email", tail));
        Equal("earlier recieved. I received email and replied\n", anchor.CaretAfter("I received email", tail));
        Check(anchor.Matches(anchor.Before(tail), tail));
        Check(!anchor.Matches("NEW " + anchor.Before(tail), tail));
        Check(!anchor.Matches(anchor.Before(tail).Replace("existing", "changed", StringComparison.Ordinal), tail));
    }
    internal static void MirrorPreservesContinuation()
    {
        var buffer = new TypingBuffer();
        long version = 0;
        foreach (var character in "prefix. I recieved email and replied\nnext")
            buffer.Handle(new(++version, character == '\n' ? NativeMethods.VkReturn : char.IsLetter(character) ? char.ToUpperInvariant(character) : 0,
                character, false, false, false, DateTimeOffset.UtcNow), Window);
        Check(buffer.TryReplaceTracked(version, "prefix. I recieved email", "I recieved email", "I received email", version + 1));
        Equal("prefix. I received email and replied\nnext", buffer.GetSnapshot().BufferText);
        Check(!buffer.TryReplaceTracked(version, "prefix. I recieved email", "I recieved email", "BAD", version + 2));
    }
    internal static void ReplayOrderAndEnterBackspace()
    {
        var guard = new TypingProtection();
        var accepted = new List<HeldKey>();
        var sent = new List<NativeMethods.Input>();
        guard.Send = inputs => { sent.AddRange(inputs); return inputs.Length; };
        guard.Replayed = keys => accepted.AddRange(keys);
        var session = guard.TryBegin(() => true, out _)!;
        var keys = new[] { Key(0x41, 'a'), Key(0x41, up: true), Key(NativeMethods.VkBack), Key(NativeMethods.VkBack, up: true), Key(NativeMethods.VkReturn), Key(NativeMethods.VkReturn, up: true), Key(0x42, 'b') };
        foreach (var key in keys) Check(guard.Capture(key));
        guard.Finish(session, () => true);
        Check(keys.SequenceEqual(accepted));
        Equal(keys.Length, sent.Count);
        Check(sent.All(input => input.Keyboard.ExtraInfo == NativeMethods.InjectionMarker));
        Check(!guard.IsActive && !guard.HasRecovery);
    }
    internal static void UncertainDestinationRetainsInput()
    {
        var guard = new TypingProtection();
        var sends = 0;
        guard.Send = inputs => { sends++; return inputs.Length; };
        var session = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(0x41, 'a')); guard.Capture(Key(0x42, 'b')); guard.Capture(Key(NativeMethods.VkBack));
        guard.Capture(Key(NativeMethods.VkReturn)); guard.Capture(Key(0x43, 'c'));
        guard.Finish(session, () => false);
        Equal(0, sends); Equal("a" + Environment.NewLine + "c", guard.GetRecovery().Text);
        Check(guard.HasRecovery && !guard.IsActive);
    }

    internal static void PendingRecoveryDoesNotBlockNextEdit()
    {
        var guard = new TypingProtection();
        var replayed = new List<HeldKey>();
        var reasons = new List<TypingRecoveryReason>();
        guard.Send = inputs => inputs.Length;
        guard.Replayed = keys => replayed.AddRange(keys);
        guard.RecoveryAvailable += reasons.Add;
        var first = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(0x41, 'a'));
        guard.Finish(first, () => false);
        var pending = guard.GetRecovery();
        Equal("a", pending.Text);

        // A retained fragment belongs to an older correction. It must neither
        // prevent a fresh protected edit nor be injected into its editor.
        var next = guard.TryBegin(() => true, out var block);
        if (next is null) throw new InvalidOperationException("Old recovery blocked a new correction.");
        Equal(TypingProtectionBlock.None, block);
        var newKey = Key(0x42, 'b');
        guard.Capture(newKey);
        guard.Finish(next, () => true);
        Check(replayed.SequenceEqual([newKey]));
        Equal(pending, guard.GetRecovery());
        Check(reasons.SequenceEqual([TypingRecoveryReason.DestinationUnconfirmed]));
    }

    internal static void RecoverySnapshotsProtectNewFragments()
    {
        var guard = new TypingProtection();
        var first = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(0x41, 'a'));
        guard.Finish(first, () => false);
        var shown = guard.GetRecovery();

        var second = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(NativeMethods.VkBack)); // Must not delete the earlier 'a'.
        guard.Capture(Key(0x42, 'b'));
        guard.Capture(Key(NativeMethods.VkReturn));
        guard.Capture(Key(NativeMethods.VkBack)); // Remove the entire line break.
        guard.Capture(Key(0x43, 'c'));
        guard.Finish(second, () => false);
        var all = guard.GetRecovery();
        Equal(2, all.BatchCount);
        Equal("a" + Environment.NewLine + Environment.NewLine + "bc", all.Text);
        guard.ClearRecoveryThrough(shown.ThroughId);
        Equal("bc", guard.GetRecovery().Text);
        guard.ClearRecoveryThrough(all.ThroughId);
        Check(!guard.HasRecovery);
    }

    internal static void ActiveSessionAndHeldKeysHaveDifferentReasons()
    {
        var guard = new TypingProtection();
        Check(guard.TryBegin(() => false, out var held) is null);
        Equal(TypingProtectionBlock.KeysHeld, held);
        var session = guard.TryBegin(() => true, out _)!;
        Check(guard.TryBegin(() => true, out var active) is null);
        Equal(TypingProtectionBlock.ActiveSession, active);
        guard.Finish(session, () => false); // No keys to recover.
        Check(!guard.HasRecovery && !guard.IsActive);
    }

    internal static void ShortcutOnlyRecoveryDoesNotBlock()
    {
        var guard = new TypingProtection();
        var session = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(NativeMethods.VkTab));
        guard.Finish(session, () => throw new InvalidOperationException("Must not replay a shortcut."));
        Equal(1, guard.GetRecovery().BatchCount);
        Equal(string.Empty, guard.GetRecovery().Text);
        var next = guard.TryBegin(() => true, out _);
        Check(next is not null);
        guard.Finish(next!, () => true);
    }
    internal static void PointerAndShortcutAreNotReplayed()
    {
        foreach (var shortcut in new[] { false, true })
        {
            var guard = new TypingProtection { Send = _ => throw new InvalidOperationException("Must not send.") };
            var session = guard.TryBegin(() => true, out _)!;
            guard.Capture(Key(0x41, 'a'));
            if (shortcut) guard.Capture(Key(NativeMethods.VkReturn, control: true)); else guard.PointerChanged();
            Check(!session.CanContinue); guard.Finish(session, () => true);
            Check(guard.HasRecovery); Equal("a", guard.GetRecovery().Text);
        }
    }
    internal static void DeadlineStopsEditsNotRecovery()
    {
        long now = 0;
        var guard = new TypingProtection(() => now) { Send = inputs => inputs.Length };
        var session = guard.TryBegin(() => true, out _)!; guard.Capture(Key(0x41, 'a'));
        Check(session.CanContinue); now = 601; Check(!session.CanContinue);
        guard.Finish(session, () => true); Check(!guard.HasRecovery && !guard.IsActive);
        Check(guard.TryBegin(() => false, out _) is null);
    }
    internal static void PartialSendDoesNotDuplicate()
    {
        var guard = new TypingProtection();
        var accepted = new List<HeldKey>(); var sends = 0;
        guard.Send = _ => { sends++; return 1; }; guard.Replayed = keys => accepted.AddRange(keys);
        var session = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(0x41, 'a')); guard.Capture(Key(0x42, 'b')); guard.Capture(Key(0x43, 'c'));
        guard.Finish(session, () => true);
        Equal(1, sends); Equal(1, accepted.Count); Equal('a', accepted[0].Character); Equal("bc", guard.GetRecovery().Text);
    }
    internal static void SenderFailureRetainsInput()
    {
        var guard = new TypingProtection { Send = _ => throw new InvalidOperationException() };
        var session = guard.TryBegin(() => true, out _)!; guard.Capture(Key(0x41, 'a')); guard.Finish(session, () => true);
        Check(!guard.IsActive); Equal("a", guard.GetRecovery().Text);
    }
    internal static void ReentrantCaptureCannotOvertake()
    {
        var guard = new TypingProtection(); var accepted = new List<HeldKey>(); var first = true;
        guard.Send = inputs => { if (first) { first = false; guard.Capture(Key(0x42, 'b')); } return inputs.Length; };
        guard.Replayed = keys => accepted.AddRange(keys);
        var session = guard.TryBegin(() => true, out _)!; guard.Capture(Key(0x41, 'a')); guard.Finish(session, () => true);
        Equal("ab", string.Concat(accepted.Select(key => key.Character)));
    }
    internal static void ContinuedTypingStress()
    {
        var random = new Random(4815);
        for (var iteration = 0; iteration < 1000; iteration++)
        {
            const string original = "I recieved email ";
            var tracked = new TrackedCorrection(Snapshot(original)); var tail = new System.Text.StringBuilder();
            for (var step = 0; step < 50; step++)
            {
                if (tail.Length > 0 && random.Next(4) == 0) tail.Length--; else tail.Append(random.Next(6) == 0 ? '\n' : (char)('a' + random.Next(26)));
                Check(tracked.TryContinuation(Snapshot(original + tail, step + 2), out var continuation));
                Equal(tail.ToString(), continuation);
                Equal("prefix I received email " + tail + " suffix", new AnchoredText("prefix ", original, " suffix").After("I received email ", continuation));
            }
        }
    }

    internal static void WordAndPunctuationBoundaries()
    {
        Check(!new TrackedCorrection(Snapshot("I typ")).Observe(Snapshot("I typed", 2)));
        Equal("I received email", TrackedCorrection.PreserveContinuationBoundary("I recieved email", "I received email.", " and replied"));
        Equal("I received email", TrackedCorrection.PreserveContinuationBoundary("I recieved email", "I received email.", ". Next"));
        Equal("I received email.", TrackedCorrection.PreserveContinuationBoundary("I recieved email", "I received email.", "\nNext"));
        Equal("I received email.", TrackedCorrection.PreserveContinuationBoundary("I recieved email.", "I received email.", " Next"));
    }

    internal static void CleanupFailureReleasesGate()
    {
        var guard = new TypingProtection();
        var session = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(0x41, 'a'));
        guard.RetainAfterCleanupFailure(session);
        Check(!guard.IsActive && guard.HasRecovery);
        Equal("a", guard.GetRecovery().Text);
    }

    internal static void PartialReplayReleasesShift()
    {
        var guard = new TypingProtection();
        var batches = new List<NativeMethods.Input[]>();
        guard.Send = inputs => { batches.Add(inputs); return 1; };
        var session = guard.TryBegin(() => true, out _)!;
        guard.Capture(Key(NativeMethods.VkLeftShift));
        guard.Capture(Key(0x41, 'A'));
        guard.Finish(session, () => true);
        Equal(2, batches.Count);
        Equal((ushort)NativeMethods.VkLeftShift, batches[1][0].Keyboard.VirtualKey);
        Check((batches[1][0].Keyboard.Flags & NativeMethods.KeyeventfKeyup) != 0);
        Equal("A", guard.GetRecovery().Text);
    }
}
