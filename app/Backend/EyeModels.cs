// Eye tracking data per headset type (design §8): DreamAirEye\eye\<TypeKey>\ holds config.json, the CNN's model.onnx,
// model_meta.json and calibration.json, and sessions\. One type's files are never carried to another type.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DreamAirEye.Eye;

namespace DreamAirEye.Backend
{
    public enum EyeEngineKind { None, Cnn }

    public static class EyeModels
    {
        public const string DreamAir = "DreamAir";
        /// <summary>What "Import model folder" copies; model.onnx is required.</summary>
        public static readonly string[] ImportFiles = { "model.onnx", "model_meta.json", "calibration.json" };

        public static string Root => Path.Combine(Paths.Data, "eye");

        /// <summary>The type's folder under <paramref name="root"/>; null for no type yet or a key that is not a plain name.</summary>
        public static string TypeDir(string root, string typeKey)
        {
            if (string.IsNullOrEmpty(typeKey) || typeKey.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || typeKey.Trim('.').Length == 0) return null;
            return Path.Combine(root, typeKey);
        }

        public static string ConfigPath(string typeDir) => Path.Combine(typeDir, "config.json");
        public static string CalibrationPath(string typeDir) => Path.Combine(typeDir, "calibration.json");
        public static string SessionsDir(string typeDir) => Path.Combine(typeDir, "sessions");
        public static bool HasModel(string typeDir) => typeDir != null && File.Exists(Path.Combine(typeDir, "model.onnx"));

        /// <summary>The engine a headset type uses: the per-user CNN (trained on the user's own eyes, reading the EyeChip cameras
        /// directly) for every headset with eye cameras; none for no type yet or a headset without an eye tracker.</summary>
        public static EyeEngineKind EngineFor(string typeKey) =>
            string.IsNullOrEmpty(typeKey) || HeadsetInfo.NoEyes(typeKey) ? EyeEngineKind.None : EyeEngineKind.Cnn;

        public static string ConfigName(EyeEngineKind k) => k == EyeEngineKind.Cnn ? "cnn" : "none";

        /// <summary>The type's config.json (defaults when missing), with the type's engine.</summary>
        public static EyeConfig LoadConfig(string typeDir, EyeEngineKind kind)
        {
            var c = typeDir != null ? EyeConfig.Load(ConfigPath(typeDir)) : new EyeConfig();
            c.Engine = ConfigName(kind);
            return c;
        }

        /// <summary>
        /// Copies model.onnx, model_meta.json and calibration.json from <paramref name="from"/> into the type's folder, each through
        /// a temporary file so the model's hot reload never sees half a file. Returns the files copied.
        /// </summary>
        /// <exception cref="InvalidOperationException">No model.onnx in the folder, or it is the type's own folder.</exception>
        public static List<string> Import(string from, string typeDir)
        {
            if (typeDir == null) throw new InvalidOperationException("The headset type is not known yet; connect the headset first.");
            if (!File.Exists(Path.Combine(from, "model.onnx"))) throw new InvalidOperationException("No model.onnx in " + from + ".");
            if (string.Equals(Path.GetFullPath(from).TrimEnd('\\'), Path.GetFullPath(typeDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("That is already this headset type's folder.");
            Directory.CreateDirectory(typeDir);
            var copied = new List<string>();
            // model.onnx last: the hot reload picks it up with its meta and calibration already in place.
            foreach (var name in ImportFiles.Skip(1).Concat(ImportFiles.Take(1)))
            {
                string src = Path.Combine(from, name);
                if (!File.Exists(src)) continue;
                string dst = Path.Combine(typeDir, name), tmp = dst + ".import";
                File.Copy(src, tmp, true);
                if (File.Exists(dst)) File.Replace(tmp, dst, null); else File.Move(tmp, dst);
                copied.Add(name);
            }
            return copied;
        }

        static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
            foreach (var d in Directory.GetDirectories(from)) CopyTree(d, Path.Combine(to, Path.GetFileName(d)));
        }
    }
}
