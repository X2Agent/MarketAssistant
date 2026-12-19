using Avalonia.Controls;
using Avalonia.VisualTree;

namespace MarketAssistant.Views.Pages.Trading;

public partial class StrategyConfigView : UserControl
{
    public StrategyConfigView()
    {
        InitializeComponent();
    }

    private void OnSymbolBoxDropDownClosed(object? sender, EventArgs e)
    {
        if (sender is not ComboBox { IsEditable: true } comboBox)
            return;

        var textBox = comboBox.FindDescendantOfType<TextBox>();
        if (textBox is null)
            return;
        textBox.Focus();
        textBox.SelectionStart = textBox.SelectionEnd = textBox.Text?.Length ?? 0;
    }
}
