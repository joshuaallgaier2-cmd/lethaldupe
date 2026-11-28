using Avalonia.Controls;
using LethalDupe.ViewModels;

namespace LethalDupe.Views;

public partial class OperationView : UserControl
{
    public OperationView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is OperationViewModel vm)
            {
                vm.LogLines.CollectionChanged += (_, _) => LogScroller.ScrollToEnd();
            }
        };
    }
}
