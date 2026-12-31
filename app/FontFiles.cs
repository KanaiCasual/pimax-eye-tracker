using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using DreamAirEye.Backend;

namespace DreamAirEye
{
    /// <summary>
    /// Archivo read from files on disk instead of the exe's resources. WPF opens a font again each time one of its faces drops
    /// out of its small face cache (switching weights and fonts as text changes), and for a font in the exe it opens it through
    /// the resource's package part, which keeps every stream it ever handed out (PackagePart's list of requested streams is
    /// never trimmed for resources). That was one stream per page shown and about three a second on Home with a game, for as
    /// long as the app ran (2026-12-08 soak). A font file is mapped for each open and unmapped when done instead.
    /// </summary>
    public static class FontFiles
    {
        static readonly string[] Names = { "archivo-400.ttf", "archivo-500.ttf", "archivo-600.ttf" };

        /// <summary>The folder Archivo is read from: the written files once Use has run, else the exe's resources (built on
        /// use: a pack URI is only valid once WPF has registered the scheme).</summary>
        static Uri folder;

        /// <summary>The fonts in this assembly's resources (named, so the tests, run from another exe, find them too).</summary>
        static string Resources => "pack://application:,,,/" + typeof(FontFiles).Assembly.GetName().Name + ";component/Fonts/";

        /// <summary>Archivo, optionally falling back to other fonts for characters it lacks ("Segoe UI").</summary>
        public static FontFamily Archivo(string fallback = null) =>
            new FontFamily(folder ?? new Uri(Resources), "./#Archivo" + (fallback == null ? "" : ", " + fallback));

        /// <summary>Writes the fonts to DreamAirEye\Fonts (again only when this build's differ; not in the runtime folder, which
        /// holds only the payload) and points the theme's text fonts (F.Text, F.Display) at them. Call before any window is
        /// created. If the files cannot be written, the resources stay in use.</summary>
        public static void Use(ResourceDictionary resources)
        {
            string dir = Path.Combine(Paths.Data, "Fonts");
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var name in Names) Write(name, Path.Combine(dir, name));
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            folder = new Uri(dir + Path.DirectorySeparatorChar);
            foreach (var key in new[] { "F.Text", "F.Display" }) Replace(resources, key, Archivo("Segoe UI"));
        }

        static void Write(string name, string path)
        {
            byte[] bytes;
            using (var input = Application.GetResourceStream(new Uri(Resources + name)).Stream)
            using (var memory = new MemoryStream()) { input.CopyTo(memory); bytes = memory.ToArray(); }
            if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes)) return;
            string temporary = path + ".new";
            File.WriteAllBytes(temporary, bytes);
            File.Delete(path);
            File.Move(temporary, path);
        }

        /// <summary>Replaces the value in the dictionary that defines the key (Theme.xaml, merged into the app's), so the
        /// theme's own styles get it too.</summary>
        static bool Replace(ResourceDictionary resources, object key, object value)
        {
            if (resources.Keys.Cast<object>().Contains(key)) { resources[key] = value; return true; }
            return resources.MergedDictionaries.Any(d => Replace(d, key, value));
        }
    }
}
