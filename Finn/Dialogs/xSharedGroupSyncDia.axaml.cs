using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Finn.Model;
using System.Collections.Generic;
using System.Linq;

namespace Finn.Dialogs;

public partial class xSharedGroupSyncDia : Window
{
    private List<SharedGroupSyncItem> _items = [];
    private readonly List<CheckBox> _checkBoxes = [];

    public bool Confirmed { get; private set; }
    public IReadOnlyList<SharedGroupSyncItem> SelectedItems => _items.Where(item => item.IsSelected && item.CanSelect).ToList();

    public xSharedGroupSyncDia()
    {
        InitializeComponent();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public void SetItems(string title, string action, IEnumerable<SharedGroupSyncItem> items)
    {
        _items = items.ToList();
        DialogHeaderControl.Title = title;
        AcceptButton.Content = action;
        ItemsPanel.Children.Clear();
        _checkBoxes.Clear();

        foreach (var item in _items)
        {
            var detailText = new TextBlock
            {
                Text = item.Details,
                FontSize = 11,
                Opacity = 0.72,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            };
            var content = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = item.ProjectName, FontWeight = Avalonia.Media.FontWeight.SemiBold }, detailText } };
            var checkBox = new CheckBox
            {
                IsChecked = item.IsSelected,
                IsEnabled = item.CanSelect,
                Content = content,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Padding = new Avalonia.Thickness(8, 6)
            };
            var itemPanel = new StackPanel { Spacing = 1 };
            itemPanel.Children.Add(checkBox);

            var keepLocalCheckBoxes = new List<CheckBox>();
            if (item.LocalProject?.IsViewer != true)
            {
                foreach (var entry in item.DiffEntries.Where(diff => diff.CanKeepLocal))
                {
                    var keepLocalCheckBox = new CheckBox
                    {
                        IsChecked = entry.KeepLocal,
                        IsEnabled = item.CanSelect && item.IsSelected,
                        Content = new TextBlock
                        {
                            Text = $"Keep local: {entry.Category} — {entry.Detail}",
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap
                        },
                        Margin = new Avalonia.Thickness(28, 0, 8, 2),
                        Padding = new Avalonia.Thickness(4, 2)
                    };
                    keepLocalCheckBox.PropertyChanged += (_, e) =>
                    {
                        if (e.Property == ToggleButton.IsCheckedProperty)
                            entry.KeepLocal = keepLocalCheckBox.IsChecked == true;
                    };
                    itemPanel.Children.Add(keepLocalCheckBox);
                    keepLocalCheckBoxes.Add(keepLocalCheckBox);
                }
            }

            checkBox.PropertyChanged += (_, e) =>
            {
                if (e.Property == ToggleButton.IsCheckedProperty)
                {
                    item.IsSelected = checkBox.IsChecked == true;
                    foreach (var keepLocalCheckBox in keepLocalCheckBoxes)
                        keepLocalCheckBox.IsEnabled = item.CanSelect && item.IsSelected;
                    UpdateSelectAllLabel();
                }
            };

            ItemsPanel.Children.Add(itemPanel);
            _checkBoxes.Add(checkBox);
        }

        if (_items.Count == 0)
            ItemsPanel.Children.Add(new TextBlock { Text = "No projects are currently in this group.", Opacity = 0.7, Margin = new Avalonia.Thickness(8) });

        UpdateSelectAllLabel();
        AcceptButton.IsEnabled = true;
    }

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        bool select = _items.Any(item => item.CanSelect && !item.IsSelected);
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i].CanSelect)
                _items[i].IsSelected = select;
            _checkBoxes[i].IsChecked = _items[i].IsSelected;
        }
        UpdateSelectAllLabel();
    }

    private void UpdateSelectAllLabel()
    {
        SelectAllButton.Content = _items.Any(item => item.CanSelect && !item.IsSelected) ? "Select All" : "Select None";
    }

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        Confirmed = true;
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
