using System.Collections.Generic;
using System.Linq;
using System.Windows;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

namespace DreamAirEye.Views
{
    /// <summary>One category of a recording: its tick says whether training uses it (<see cref="EyeRecordings.SetIgnored"/>).</summary>
    public sealed class EyeCategoryToggle : Observable
    {
        readonly string folder;
        readonly EyeTraining training;
        readonly System.Action<string> changed;
        bool used;
        public EyeCategoryToggle(string folder, string id, bool used, EyeTraining training, System.Action<string> changed)
        { this.folder = folder; Id = id; this.used = used; this.training = training; this.changed = changed; }
        public string Id { get; }
        public string Name => EyeCategories.Name(Id);
        /// <summary>Training learns from this category of the recording. Unticking leaves it out; the files stay.</summary>
        public bool Used
        {
            get => used;
            set
            {
                if (used == value) return;
                string text = training.SetIgnored(folder, Id, !value);
                used = !EyeRecordings.Ignored(folder).Contains(Id);   // as it is on disk: a refused change (training running) puts the tick back
                Raise();
                changed?.Invoke(text);
            }
        }
    }

    /// <summary>One recording in the list, with its tick and what training uses of it.</summary>
    public sealed class EyeRecordingRow : Observable
    {
        public EyeRecordingRow(EyeRecordingInfo info, EyeTraining training = null, System.Action<string> changed = null)
        {
            Info = info;
            // a recording that never finished is never trained on, so there is nothing to choose
            Toggles = info.Complete && training != null ? info.Categories.Select(id => new EyeCategoryToggle(info.Folder, id, !info.Ignored.Contains(id), training, changed)).ToList() : new List<EyeCategoryToggle>();
        }
        public EyeRecordingInfo Info { get; }
        public IReadOnlyList<EyeCategoryToggle> Toggles { get; }
        public bool HasToggles => Toggles.Count > 0;
        bool selected;
        public bool Selected { get => selected; set => Set(ref selected, value); }
    }

    /// <summary>
    /// The headset type's recordings, newest first, for deleting ones that went wrong (<see cref="EyeTraining.DeleteRecordings"/>:
    /// to the Recycle Bin, and the next training replaces the model) and for leaving a category of one out of training. Opened from the Eye page's Recordings row.
    /// </summary>
    public partial class EyeRecordingsWindow : Window
    {
        public static EyeRecordingsWindow Current { get; private set; }

        readonly string sessionsDir;
        readonly EyeTraining training;
        List<EyeRecordingRow> rows = new List<EyeRecordingRow>();

        EyeRecordingsWindow(string sessionsDir, EyeTraining training)
        {
            this.sessionsDir = sessionsDir; this.training = training;
            InitializeComponent();
            Closed += (s, e) => { if (Current == this) Current = null; };
            Fill();
        }

        public static EyeRecordingsWindow Open(string sessionsDir, EyeTraining training, Window owner)
        {
            if (Current != null) { Current.Fill(); Current.Activate(); return Current; }
            var w = new EyeRecordingsWindow(sessionsDir, training);
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            WindowPlace.CentreOnPrimaryAtStart(w);
            Current = w;
            w.Show();
            return w;
        }

        /// <summary>The list as it is on disk now.</summary>
        public IReadOnlyList<EyeRecordingRow> Rows => rows;

        void Fill()
        {
            var ticked = new HashSet<string>(rows.Where(r => r.Selected).Select(r => r.Info.Folder));
            rows = EyeRecordings.List(sessionsDir).Select(i => new EyeRecordingRow(i, training, text => { Fill(); StatusText.Text = text; })).ToList();
            foreach (var r in rows) r.Selected = ticked.Contains(r.Info.Folder);
            foreach (var r in rows) r.PropertyChanged += (s, e) => Update();
            Items.ItemsSource = rows;
            Update();
        }

        void Update()
        {
            int n = rows.Count(r => r.Selected);
            DeleteButton.IsEnabled = n > 0;
            DeleteButton.Content = n > 0 ? "Delete " + n + "…" : "Delete selected…";
            IncompleteButton.IsEnabled = rows.Any(r => !r.Info.Complete);
            if (rows.Count == 0) StatusText.Text = "No recordings for this headset type.";
        }

        void OnSelectIncomplete(object sender, RoutedEventArgs e)
        {
            foreach (var r in rows) r.Selected = !r.Info.Complete;
        }

        /// <summary>Deletes the ticked recordings once the user agrees; what happened shows underneath.</summary>
        public string DeleteSelected(bool ask = true)
        {
            var sel = rows.Where(r => r.Selected).ToList();
            if (sel.Count == 0) return null;
            string names = string.Join("\n", sel.Take(8).Select(r => "• " + r.Info.Title)) + (sel.Count > 8 ? "\n… and " + (sel.Count - 8) + " more" : "");
            if (ask && MessageBox.Show(this, (sel.Count == 1 ? "Delete this recording?" : "Delete these " + sel.Count + " recordings?") + "\n\n" + names
                    + "\n\nThey go to the Recycle Bin. Train again afterwards: the next training replaces the current model.",
                    "Delete recordings", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return null;
            string text = training.DeleteRecordings(sel.Select(r => r.Info.Folder).ToList());
            Fill();
            StatusText.Text = text;
            return text;
        }

        void OnDelete(object sender, RoutedEventArgs e) => DeleteSelected();

        void OnClose(object sender, RoutedEventArgs e) => Close();
    }
}
