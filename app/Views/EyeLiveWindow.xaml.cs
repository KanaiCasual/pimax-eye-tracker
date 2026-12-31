using System;
using System.Windows;

namespace DreamAirEye.Views
{
    /// <summary>The live view popped out of the Eye page: one window at a time; when it closes the view goes back where it was.</summary>
    public partial class EyeLiveWindow : Window
    {
        readonly Action closed;

        /// <summary>The open window, or null.</summary>
        public static EyeLiveWindow Current { get; private set; }
        /// <summary>Whether this window shows <paramref name="view"/>.</summary>
        public bool Hosts(EyeLiveView view) => ReferenceEquals(Host.Content, view);

        EyeLiveWindow(EyeLiveView view, Action closed)
        {
            this.closed = closed;
            InitializeComponent();
            Host.Content = view;
        }

        /// <summary>The view in its own window, or the open window brought to the front. <paramref name="closed"/> runs once the
        /// window has closed and let go of the view.</summary>
        public static EyeLiveWindow Open(EyeLiveView view, Window owner, Action closed)
        {
            if (Current != null) { Current.Activate(); return Current; }
            var w = new EyeLiveWindow(view, closed);
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            WindowPlace.CentreOnPrimaryAtStart(w);
            Current = w;
            w.Show();
            return w;
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            Host.Content = null;
            if (Current == this) Current = null;
            closed?.Invoke();
        }
    }
}
