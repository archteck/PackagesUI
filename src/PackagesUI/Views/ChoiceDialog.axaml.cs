using Avalonia.Controls;
using Avalonia.Input;

namespace PackagesUI.Views;

/// <summary>A small modal question with a few buttons. Returns the index of the button pressed, or -1.</summary>
public partial class ChoiceDialog : Window
{
    // For the XAML previewer.
    public ChoiceDialog() : this("PackagesUI", "Question?", ["OK"], 0, 0)
    {
    }

    public ChoiceDialog(string title, string message, IReadOnlyList<string> buttons, int defaultIndex, int accentIndex)
    {
        ArgumentNullException.ThrowIfNull(buttons);
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        for (var i = 0; i < buttons.Count; i++)
        {
            var index = i;
            var button = new Button { Content = buttons[i], MinWidth = 90, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
            if (i == accentIndex)
            {
                button.Classes.Add("accent");
            }

            if (i == defaultIndex)
            {
                button.IsDefault = true;
            }

            button.Click += (_, _) => Close(index);
            Buttons.Children.Add(button);
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close(-1);
            }
        };
    }

    public static async Task<int> AskAsync(Window owner, string title, string message, IReadOnlyList<string> buttons,
        int defaultIndex = 0, int accentIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return await new ChoiceDialog(title, message, buttons, defaultIndex, accentIndex).ShowDialog<int?>(owner) ?? -1;
    }
}
