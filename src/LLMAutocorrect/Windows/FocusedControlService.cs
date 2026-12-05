using System.Windows.Automation;
using System.Runtime.InteropServices;
using LLMAutocorrect.Models;

namespace LLMAutocorrect.Windows;

public sealed class FocusedControlService
{
    private AutomationElement? _lastObservedElement;
    internal AutomationElement? LastObservedElement => Volatile.Read(ref _lastObservedElement);

    public FocusedControlIdentity GetCurrent()
    {
        Volatile.Write(ref _lastObservedElement, null);
        try
        {
            var element = AutomationElement.FocusedElement;
            if (element is null) return new(null, false, false);
            var id = string.Join('.', element.GetRuntimeId());
            var isPassword = element.Current.IsPassword;
            var editable = element.TryGetCurrentPattern(ValuePattern.Pattern, out _) ||
                           element.TryGetCurrentPattern(TextPattern.Pattern, out _);
            if (!isPassword) Volatile.Write(ref _lastObservedElement, element);
            return new(id, isPassword, editable, element.Current.Name ?? string.Empty,
                element.Current.AutomationId ?? string.Empty, element.Current.ClassName ?? string.Empty);
        }
        catch (ElementNotAvailableException) { return new(null, false, false); }
        catch (InvalidOperationException) { return new(null, false, false); }
        catch (COMException) { return new(null, false, false); }
        catch (UnauthorizedAccessException) { return new(null, false, false); }
        catch (ArgumentException) { return new(null, false, false); }
    }
}
