using System.Windows;
using System.Windows.Controls;
using LLMAutocorrect.Input;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;

namespace LLMAutocorrect.UI;

internal static class HeldTypingRecovery
{
    internal static void Show(TypingProtection protection)
    {
        var recovery = protection.GetRecovery();
        if (recovery.BatchCount == 0) return;
        var window = new Window
        {
            Title = "Spellchecker — recover held typing", Width = 560, Height = 430,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Icon = ApplicationIcon.CreateWindowIcon()
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = recovery.Text.Length == 0
                ? "Some keys could not be replayed safely, but there is no printable text to copy. " +
                    "You can dismiss this recovery. Spellchecker can still apply new corrections."
                : "Copy the held text below and paste it where you want it. Separate fragments are divided by a blank line. " +
                    "Shortcuts and cursor/delete actions are not replayed; Backspace only removes characters within its own fragment. " +
                    "Spellchecker can still apply new corrections.",
            TextWrapping = TextWrapping.Wrap
        });
        var text = new TextBox
        {
            Text = recovery.Text, IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, Height = 130, Margin = new Thickness(0, 12, 0, 12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        panel.Children.Add(text);
        var copy = new Button { Content = "Copy text", IsEnabled = recovery.Text.Length > 0, Padding = new Thickness(12, 6, 12, 6) };
        copy.Click += (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(text.Text); }
            catch (System.Runtime.InteropServices.ExternalException)
            { System.Windows.MessageBox.Show(window, "The clipboard is busy. Select the text and copy it when available."); }
        };
        panel.Children.Add(copy);
        var clear = new Button { Content = recovery.Text.Length == 0 ? "Dismiss recovery" : "I recovered it — clear shown input", Margin = new Thickness(0, 8, 0, 0) };
        clear.Click += (_, _) => { protection.ClearRecoveryThrough(recovery.ThroughId); window.Close(); };
        panel.Children.Add(clear);
        window.Content = panel;
        window.Show();
    }
}
