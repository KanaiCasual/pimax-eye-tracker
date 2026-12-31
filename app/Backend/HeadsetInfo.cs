using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DreamAirEye.Backend
{
    /// <summary>The Tobii eye camera chip inside a Pimax headset. The XR5 is in the Dream Air, the Dream Air SE and the Crystal Super
    /// 8K micro-OLED; the VR4 is in the Crystal Super QLED variants (50 PPD, 57 PPD, Ultrawide) and the Crystal.</summary>
    public enum EyeChip { None, XR5, VR4 }

    /// <summary>A headset as the app knows it: what the user calls it, the folder name its model lives under, and what its eye
    /// cameras allow.</summary>
    public sealed class Headset
    {
        /// <summary>USB serial of the headset; empty when none is plugged in.</summary>
        public string Serial = "";
        /// <summary>USB product ID (vendor 0x34A4); 0 when none is plugged in or the headset is only known by its eye chip.</summary>
        public int Product;
        public EyeChip Chip;
        /// <summary>The folder name under eye\ for this type's models, calibration and recordings; empty when no headset is there.</summary>
        public string Key = "";
        /// <summary>The name as shown to the user, e.g. "Pimax Dream Air".</summary>
        public string Name = "";
        /// <summary>The headset has eye cameras this app can use.</summary>
        public bool HasEyes;
        public bool Present => Key.Length > 0;
    }

    /// <summary>
    /// Which Pimax headset is plugged in, from Windows' list of present USB devices (USB\VID_34A4&amp;PID_xxxx\serial for the
    /// headset, USB\VID_2104&amp;PID_xxxx\serial for its Tobii eye chip). Nothing is opened: this is the list Device Manager shows.
    /// </summary>
    public static class HeadsetInfo
    {
        public const int DreamAirProduct = 0x44, DreamAirSeProduct = 0x42, CrystalSuperProduct = 0x40, CrystalProduct = 0x12, CrystalLightProduct = 0x18;

        /// <summary>The headsets' product IDs, vendor 0x34A4. 0x0043 is a USB-only interface the Dream Air also shows; the Crystal Super's
        /// four variants share 0x0040 and differ by their eye chip.</summary>
        static readonly Regex HeadsetId = new Regex(@"^USB\\VID_34A4&PID_(0040|0042|0043|0044|0012|0018)\\([^\\&]+)$", RegexOptions.IgnoreCase);
        static readonly Regex ChipId = new Regex(@"^USB\\VID_2104&PID_([0-9A-F]{4})\\([^\\]+)$", RegexOptions.IgnoreCase);

        /// <summary>The eye chip's product IDs (vendor 0x2104): 0561 is the XR5, 0220 the VR4. Other IDs are told by the serial's
        /// prefix (XR5…, VR4…, VRD…).</summary>
        public static EyeChip ChipOf(string pid, string serial)
        {
            if (string.Equals(pid, "0561", StringComparison.OrdinalIgnoreCase)) return EyeChip.XR5;
            if (string.Equals(pid, "0220", StringComparison.OrdinalIgnoreCase)) return EyeChip.VR4;
            if (serial.StartsWith("XR5", StringComparison.OrdinalIgnoreCase)) return EyeChip.XR5;
            if (serial.StartsWith("VR4", StringComparison.OrdinalIgnoreCase) || serial.StartsWith("VRD", StringComparison.OrdinalIgnoreCase)) return EyeChip.VR4;
            return EyeChip.None;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_SizeW(out int length, string filter, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, int length, int flags);
        const int FilterEnumerator = 0x1, FilterPresent = 0x100;

        /// <summary>The connected headset, or one with no key when none is plugged in (or the list cannot be read).</summary>
        public static Headset Find()
        {
            try
            {
                if (CM_Get_Device_ID_List_SizeW(out int length, "USB", FilterEnumerator | FilterPresent) != 0 || length <= 1) return new Headset();
                var buffer = new char[length];
                if (CM_Get_Device_ID_ListW("USB", buffer, length, FilterEnumerator | FilterPresent) != 0) return new Headset();
                return Match(new string(buffer).Split('\0'));
            }
            catch { return new Headset(); }
        }

        /// <summary>The headset among device instance IDs. IDs Windows made up for devices without a serial contain '&amp;'.</summary>
        public static Headset Match(IEnumerable<string> ids)
        {
            var list = ids.ToList();
            // 0x0043 is only the headset's USB side; any other headset ID wins over it.
            var m = list.Select(id => HeadsetId.Match(id)).Where(x => x.Success)
                .OrderBy(x => Convert.ToInt32(x.Groups[1].Value, 16) == 0x43 ? 1 : 0).FirstOrDefault();
            var chip = EyeChip.None;
            foreach (var id in list)
            {
                var c = ChipId.Match(id);
                if (!c.Success) continue;
                chip = ChipOf(c.Groups[1].Value, c.Groups[2].Value);
                if (chip != EyeChip.None) break;
            }
            if (m == null) return chip == EyeChip.None ? new Headset() : Describe(0, "", chip);
            return Describe(Convert.ToInt32(m.Groups[1].Value, 16), m.Groups[2].Value, chip);
        }

        /// <summary>Names a headset from its product ID and eye chip. A headset the table does not know but whose eye chip is there is
        /// still a headset with eye tracking.</summary>
        public static Headset Describe(int product, string serial, EyeChip chip)
        {
            var h = new Headset { Serial = serial ?? "", Product = product, Chip = chip };
            switch (product)
            {
                case 0x43: case DreamAirProduct: h.Key = EyeModels.DreamAir; h.Name = "Pimax Dream Air"; h.HasEyes = true; break;
                case DreamAirSeProduct: h.Key = "DreamAirSE"; h.Name = "Pimax Dream Air SE"; h.HasEyes = true; break;
                case CrystalSuperProduct:
                    h.Key = chip == EyeChip.XR5 ? "CrystalSuperOLED" : chip == EyeChip.VR4 ? "CrystalSuperQLED" : "CrystalSuper";
                    h.Name = chip == EyeChip.XR5 ? "Pimax Crystal Super (8K OLED)" : chip == EyeChip.VR4 ? "Pimax Crystal Super (QLED)" : "Pimax Crystal Super";
                    h.HasEyes = chip != EyeChip.None; break;
                case CrystalProduct: h.Key = "Crystal"; h.Name = "Pimax Crystal"; h.HasEyes = chip != EyeChip.None; break;
                case CrystalLightProduct: h.Key = "CrystalLight"; h.Name = "Pimax Crystal Light"; break;
                default:
                    h.Key = "Pimax" + chip; h.Name = "Pimax headset (" + chip + " eye cameras)"; h.HasEyes = true; break;
            }
            return h;
        }

        /// <summary>What to tell the user about the plugged-in headset; null when its eyes can be tracked.</summary>
        public static string Problem(Headset h) =>
            h == null || !h.Present ? "No Pimax headset with eye tracking is plugged in."
            : h.Product == CrystalLightProduct ? "The Pimax Crystal Light has no eye tracker."
            : !h.HasEyes ? "The " + h.Name + "'s eye cameras are not showing up. Check that the headset is on and that Pimax Play's eye tracking is installed."
            : null;

        /// <summary>The headset type's name as the app shows it, from the folder key.</summary>
        public static string TypeName(string key)
        {
            switch (key ?? "")
            {
                case "DreamAir": return "Dream Air";
                case "DreamAirSE": return "Dream Air SE";
                case "CrystalSuperOLED": return "Crystal Super (8K OLED)";
                case "CrystalSuperQLED": return "Crystal Super (QLED)";
                case "CrystalSuper": return "Crystal Super";
                case "Crystal": return "Crystal";
                case "CrystalLight": return "Crystal Light";
                case "PimaxXR5": return "Pimax headset (XR5 eye cameras)";
                case "PimaxVR4": return "Pimax headset (VR4 eye cameras)";
            }
            return key != null && key.StartsWith("CrystalSuper", StringComparison.OrdinalIgnoreCase) ? "Crystal Super" : key ?? "";
        }

        /// <summary>The headset types with no eye tracker or no way yet to tell which it is.</summary>
        public static bool NoEyes(string key) => key == "CrystalLight" || key == "CrystalSuper";
    }
}
