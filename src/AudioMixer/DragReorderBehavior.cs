using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioMixer;

public static class DragReorderBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(DragReorderBehavior), new PropertyMetadata(false, OnEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static event EventHandler<ItemsControl>? ItemsReordered;

    private static ItemsControl? _dragSource;
    private static object? _dragItem;
    private static Point _dragStart;
    private static bool _dragStarted;

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ItemsControl items) return;
        if ((bool)e.NewValue)
        {
            items.AllowDrop = true;
            items.PreviewMouseLeftButtonDown += OnMouseLeftButtonDown;
            items.PreviewMouseMove += OnMouseMove;
            items.DragOver += OnDragOver;
            items.Drop += OnDrop;
        }
        else
        {
            items.AllowDrop = false;
            items.PreviewMouseLeftButtonDown -= OnMouseLeftButtonDown;
            items.PreviewMouseMove -= OnMouseMove;
            items.DragOver -= OnDragOver;
            items.Drop -= OnDrop;
        }
    }

    private static void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ItemsControl items) return;
        if (e.OriginalSource is not FrameworkElement element || element.Tag as string != "DragHandle") return;

        _dragSource = items;
        _dragItem = ItemFromElement(items, element);
        _dragStart = e.GetPosition(items);
        _dragStarted = false;
    }

    private static void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not ItemsControl items || !ReferenceEquals(items, _dragSource) || _dragItem == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            Reset();
            return;
        }
        if (_dragStarted || (e.GetPosition(items) - _dragStart).Length < 6) return;

        _dragStarted = true;
        DragDrop.DoDragDrop(items, _dragItem, DragDropEffects.Move);
        Reset();
    }

    private static void OnDragOver(object sender, DragEventArgs e)
    {
        if (sender is not ItemsControl items || !e.Data.GetDataPresent(typeof(DeviceRow)))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        var target = ItemFromPoint(items, e.GetPosition(items));
        e.Effects = target != null && !ReferenceEquals(target, _dragItem)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private static void OnDrop(object sender, DragEventArgs e)
    {
        if (sender is not ItemsControl items || items.ItemsSource is not IList itemsList ||
            e.Data.GetData(typeof(DeviceRow)) is not DeviceRow dragged) return;

        var target = ItemFromPoint(items, e.GetPosition(items));
        int oldIndex = itemsList.IndexOf(dragged);
        int newIndex = target == null ? itemsList.Count - 1 : itemsList.IndexOf(target);
        if (oldIndex >= 0 && newIndex >= 0 && oldIndex != newIndex)
        {
            itemsList.RemoveAt(oldIndex);
            if (oldIndex < newIndex) newIndex--;
            itemsList.Insert(newIndex, dragged);
            ItemsReordered?.Invoke(null, items);
        }
        e.Handled = true;
    }

    private static object? ItemFromPoint(ItemsControl items, Point point)
    {
        var element = items.InputHitTest(point) as DependencyObject;
        return element == null ? null : ItemFromElement(items, element);
    }

    private static object? ItemFromElement(ItemsControl items, DependencyObject element)
    {
        while (element != null && !ReferenceEquals(element, items))
        {
            var container = ItemsControl.ContainerFromElement(items, element);
            if (container != null)
                return items.ItemContainerGenerator.ItemFromContainer(container);
            element = VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private static void Reset()
    {
        _dragSource = null;
        _dragItem = null;
        _dragStarted = false;
    }
}
