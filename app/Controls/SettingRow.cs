using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DreamAirEye.Controls
{
    /// <summary>
    /// One setting row (Theme.xaml "Row"): Label and Description on the left, the control (Content) on the right, an optional
    /// Marker after the label. This app's settings have no saved defaults to compare against, so the Changed bar and Reset link
    /// of the theme's template never show.
    /// </summary>
    public sealed class SettingRow : ContentControl
    {
        public static readonly RoutedCommand ResetCommand = new RoutedCommand("Reset", typeof(SettingRow));

        public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
        public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
        public static readonly DependencyProperty MarkerProperty = DependencyProperty.Register(nameof(Marker), typeof(object), typeof(SettingRow), new PropertyMetadata(null));
        static readonly DependencyPropertyKey IsChangedKey = DependencyProperty.RegisterReadOnly(nameof(IsChanged), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
        public static readonly DependencyProperty IsChangedProperty = IsChangedKey.DependencyProperty;

        public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
        public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
        public object Marker { get => GetValue(MarkerProperty); set => SetValue(MarkerProperty, value); }
        /// <summary>Always false here (see the class summary).</summary>
        public bool IsChanged => (bool)GetValue(IsChangedProperty);
    }
}
