using System.Text;
using LLMAutocorrect.Windows;

namespace LLMAutocorrect.Input;

internal enum TypingProtectionBlock { None, ActiveSession, KeysHeld }
internal enum TypingRecoveryReason { PointerChanged, Shortcut, DestinationUnconfirmed, PartialReplay, ReplayFailed, CleanupFailed }
internal readonly record struct TypingRecoverySnapshot(long ThroughId, int BatchCount, string Text);

internal sealed record HeldKey(int VirtualKey, uint ScanCode, uint Flags, bool IsUp,
    char? Character, bool Control, bool Alt, bool Shift)
{
    internal bool ChangesFocus => !IsUp && (Control || Alt || VirtualKey is 0x5B or 0x5C or NativeMethods.VkTab);
    internal NativeMethods.Input ToInput() => new()
    {
        Type = NativeMethods.InputKeyboard,
        Keyboard = new()
        {
            VirtualKey = VirtualKey == 0xE7 ? (ushort)0 : (ushort)VirtualKey,
            ScanCode = (ushort)ScanCode,
            Flags = (IsUp ? NativeMethods.KeyeventfKeyup : 0) |
                (VirtualKey == 0xE7 ? NativeMethods.KeyeventfUnicode : (Flags & 1)),
            ExtraInfo = NativeMethods.InjectionMarker
        }
    };
}

// Hook callbacks only append to this in-memory list. They never wait for UIA,
// the clipboard, the model, or the editor. Finish runs on the hook's dispatcher
// so new physical events cannot overtake a drained batch.
public sealed class TypingProtection
{
    private readonly object _gate = new();
    private readonly Func<long> _now;
    private Session? _active;
    private readonly List<RecoveryEntry> _recovery = [];
    private long _nextRecoveryId;
    internal Action<IReadOnlyList<HeldKey>>? Replayed { get; set; }
    internal Action<Action> OnHookThread { get; set; } = action => action();
    internal Func<NativeMethods.Input[], int> Send { get; set; } = SendNative;
    internal event Action<TypingRecoveryReason>? RecoveryAvailable;
    public bool HasRecovery { get { lock (_gate) return _recovery.Count != 0; } }
    internal bool IsActive { get { lock (_gate) return _active is not null; } }

    public TypingProtection() : this(() => Environment.TickCount64) { }
    internal TypingProtection(Func<long> now) => _now = now;

    internal Session? TryBegin(Func<bool> keysReleased, out TypingProtectionBlock block)
    {
        lock (_gate)
        {
            // Recoverable text from an older edit is never replayed by a new session.
            // Keep it available to the user without making correction depend on it.
            block = _active is not null ? TypingProtectionBlock.ActiveSession :
                !keysReleased() ? TypingProtectionBlock.KeysHeld : TypingProtectionBlock.None;
            if (block != TypingProtectionBlock.None) return null;
            return _active = new Session(this, _now());
        }
    }

    internal bool Capture(HeldKey key)
    {
        lock (_gate)
        {
            if (_active is null) return false;
            _active.Keys.Add(key);
            if (key.ChangesFocus || key.VirtualKey == NativeMethods.VkEscape) _active.Aborted = true;
            // Stop further mutation at the next boundary. Continue retaining input
            // until cleanup finishes, rather than leaking a key into a selection.
            if (_active.Keys.Count >= 256) _active.Aborted = true;
            return true;
        }
    }

    internal void PointerChanged()
    {
        lock (_gate) if (_active is not null) { _active.Aborted = true; _active.PointerChanged = true; }
    }

    internal bool CanContinue(Session session)
    {
        lock (_gate) return _active == session && !session.Aborted && _now() - session.Started < 600;
    }

    internal void Finish(Session session, Func<bool> safeDestination)
    {
        TypingRecoveryReason? recoveryReason = null;
        var replayed = new List<HeldKey>();
        OnHookThread(() =>
        {
            lock (_gate)
            {
                if (_active != session) return;
                try
                {
                    // Never replay shortcuts that can move focus or send a message.
                    // Those remain recoverable, not silently executed later.
                    while (session.Keys.Count != 0)
                    {
                        if (session.PointerChanged || session.Keys.Any(key => key.ChangesFocus) || !safeDestination())
                        {
                            recoveryReason = session.PointerChanged ? TypingRecoveryReason.PointerChanged :
                                session.Keys.Any(key => key.ChangesFocus) ? TypingRecoveryReason.Shortcut :
                                TypingRecoveryReason.DestinationUnconfirmed;
                            Retain(session.Keys);
                            return;
                        }
                        var batch = session.Keys.ToArray();
                        var sent = Math.Clamp(Send(batch.Select(key => key.ToInput()).ToArray()), 0, batch.Length);
                        replayed.AddRange(batch.Take(sent));
                        session.Keys.RemoveRange(0, sent);
                        if (sent != batch.Length)
                        {
                            // Never retry an accepted prefix: it may already have
                            // changed the document. Retain only the unsent suffix.
                            recoveryReason = TypingRecoveryReason.PartialReplay;
                            Retain(session.Keys);
                            // A partial batch may have accepted Shift-down but not
                            // its release. Neutralize only accepted modifier downs,
                            // never repeat any accepted text/navigation event.
                            var heldModifiers = new Dictionary<int, HeldKey>();
                            foreach (var accepted in replayed.Where(key => GlobalKeyboardHook.IsModifierKey(key.VirtualKey)))
                                if (accepted.IsUp) heldModifiers.Remove(accepted.VirtualKey);
                                else heldModifiers[accepted.VirtualKey] = accepted;
                            if (heldModifiers.Count != 0)
                                try { Send(heldModifiers.Values.Select(key => (key with { IsUp = true }).ToInput()).ToArray()); } catch { }
                            return;
                        }
                    }
                }
                catch
                {
                    // A failed sender is not permission to discard held input or
                    // retry an unknown prefix. Keep the remaining batch for recovery.
                    if (Retain(session.Keys)) recoveryReason = TypingRecoveryReason.ReplayFailed;
                }
                finally
                {
                    _active = null;
                    if (replayed.Count != 0)
                        try { Replayed?.Invoke(replayed); } catch { /* Never resend an accepted batch. */ }
                }
            }
        });
        if (recoveryReason is { } reason) NotifyRecovery(reason);
    }

    internal TypingRecoverySnapshot GetRecovery()
    {
        lock (_gate)
            return new(_recovery.Count == 0 ? 0 : _recovery[^1].Id, _recovery.Count,
                string.Join(Environment.NewLine + Environment.NewLine, _recovery.Select(entry => entry.Text)
                    .Where(text => text.Length != 0)));
    }

    // A recovery dialog may still be open when another session retains input.
    // Acknowledge only the entries actually shown in that dialog.
    internal void ClearRecoveryThrough(long throughId)
    {
        lock (_gate) _recovery.RemoveAll(entry => entry.Id <= throughId);
    }

    internal void RetainAfterCleanupFailure(Session session)
    {
        bool retained;
        lock (_gate)
        {
            if (_active != session) return;
            retained = Retain(session.Keys);
            _active = null;
        }
        if (retained) NotifyRecovery(TypingRecoveryReason.CleanupFailed);
    }

    private bool Retain(IReadOnlyList<HeldKey> keys)
    {
        if (keys.Count == 0) return false;
        var text = new StringBuilder();
        // Backspace only applies inside this fragment, not to previously saved
        // text from a separate typing session or from a different editor.
        foreach (var key in keys.Where(key => !key.IsUp && !key.Control && !key.Alt))
        {
            if (key.VirtualKey == NativeMethods.VkBack && text.Length > 0)
            {
                var count = text.Length > 1 && char.IsSurrogatePair(text[^2], text[^1]) ? 2 : 1;
                text.Length -= count;
            }
            else if (key.VirtualKey == NativeMethods.VkReturn) text.Append('\n');
            else if (key.Character is { } character && !char.IsControl(character)) text.Append(character);
        }
        _recovery.Add(new(++_nextRecoveryId, text.ToString().ReplaceLineEndings()));
        return true;
    }

    private void NotifyRecovery(TypingRecoveryReason reason)
    {
        try { RecoveryAvailable?.Invoke(reason); } catch { /* A notification cannot cause another insertion. */ }
    }

    private sealed record RecoveryEntry(long Id, string Text);

    private static unsafe int SendNative(NativeMethods.Input[] inputs)
    {
        fixed (NativeMethods.Input* pointer = inputs)
            return (int)NativeMethods.SendInput((uint)inputs.Length, pointer,
                System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.Input>());
    }

    internal sealed class Session(TypingProtection owner, long started)
    {
        internal long Started { get; } = started;
        internal List<HeldKey> Keys { get; } = [];
        internal bool Aborted { get; set; }
        internal bool PointerChanged { get; set; }
        internal bool CanContinue => owner.CanContinue(this);
    }
}
