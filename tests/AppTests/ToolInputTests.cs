using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using DreamAirEye.Overlay;
using HeadsetOverlays = DreamAirEye.Overlay.HeadsetOverlays;

// The headset tools' controller buttons through SteamVR Input (HeadsetOverlays.Input): The app's action set is active only while
// a tool is open in the headset and given back, with an UpdateActionState of no sets, however the tool ends. No SteamVR runs:
// a fake stands in for SteamVR Input and records the calls.
static partial class Program
{
    /// <summary>Stands in for SteamVR Input: each UpdateActionState as "set@priority", one with no sets as "none"; counts the reads.</summary>
    sealed class FakeActionInput : IActionInput
    {
        public readonly List<string> Calls = new List<string>();
        public int Reads, UpdateError, ReleaseError, DemoteError;
        /// <summary>The action SteamVR reports pressed when it is next read.</summary>
        public ulong Press;
        public int UpdateActionState(ulong set, int priority) { Calls.Add(set + "@" + priority); return priority == 0 ? DemoteError : UpdateError; }
        public int ReleaseActionSets() { Calls.Add("none"); return ReleaseError; }
        public bool DigitalPressed(ulong action, out int error) { Reads++; error = 0; if (action != Press) return false; Press = 0; return true; }
        public string Take() { string s = string.Join(" ", Calls); Calls.Clear(); return s; }
    }

    static void ToolInputLifecycle()
    {
        const ulong Set = 7, Confirm = 11, Back = 12;
        string on = Set + "@" + HeadsetOverlays.ToolInput.Priority;
        var vr = new FakeActionInput();
        var input = new HeadsetOverlays.ToolInput();
        int error = 0;
        HeadsetOverlays.CalAction? Tick(bool toolOpen) => input.Tick(vr, toolOpen, out error);
        void Ticks(bool toolOpen, int n) { for (int i = 0; i < n; i++) Tick(toolOpen); }

        Check(HeadsetOverlays.ToolInput.Priority == 0x01000000, "priority k_nActionSetOverlayGlobalPriorityMin (0x01000000): the lowest that takes the buttons from the game, nothing above it");

        Ticks(true, 3);
        Check(vr.Take() == "" && !input.Active, "before SteamVR Input accepts the manifest: a tool open activates nothing");

        input.Register(Set, Confirm, Back);
        Ticks(false, 20);
        Check(vr.Take() == "" && vr.Reads == 0 && !input.Active, "no tool open: 20 ticks make no SteamVR Input call and read no button");

        Ticks(true, 3);
        Check(vr.Take() == on + " " + on + " " + on && input.Active && vr.Reads == 6, "a tool open: every tick makes the set active at that priority, then reads confirm and back");

        vr.Press = Back; var back = Tick(true);
        vr.Press = Confirm; var confirm = Tick(true);
        vr.Take();
        Check(back == HeadsetOverlays.CalAction.Back && confirm == HeadsetOverlays.CalAction.Confirm && Tick(true) == null,
              "a press is read once while a tool is open: back, confirm");

        int reads = vr.Reads; vr.Take();
        var closing = Tick(false);
        Check(vr.Take() == "none" && !input.Active && closing == null && error == 0, "the tool closes (a button, a timeout or an error: it is no longer open): one call with no sets at the next tick");
        vr.Press = Confirm;
        Ticks(false, 20);
        Check(vr.Take() == "" && vr.Reads == reads && !input.Active, "closed: no call and no read in the next 20 ticks, a press is left to the game");
        vr.Press = 0;

        // SteamVR refuses the activation: no read, and it is given back all the same.
        vr.UpdateError = 18;
        Tick(true);
        Check(vr.Take() == on && error == 18 && input.Active && vr.Reads == reads, "SteamVR refuses the activation (input error 18): no read, the set counts as taken");
        vr.UpdateError = 0;
        Tick(false);
        Check(vr.Take() == "none" && !input.Active, "and on close it is given back like any other");

        // SteamVR refuses to give it back: tried again every tick until it does.
        Tick(true); vr.Take();
        vr.ReleaseError = 4; vr.DemoteError = 4;
        Tick(false);
        bool kept = input.Active && error == 4 && vr.Take() == "none " + Set + "@0";
        Tick(false);
        bool again = input.Active && vr.Take() == "none " + Set + "@0";
        vr.ReleaseError = 0; vr.DemoteError = 0;
        Tick(false); Ticks(false, 5);
        Check(kept && again && !input.Active && vr.Take() == "none", "both ways of giving it back refused: tried again every tick until SteamVR takes it, then no more calls");

        // SteamVR refuses a call with no sets (its documentation speaks of one or more): the set drops to priority 0.
        Tick(true); vr.Take();
        vr.ReleaseError = 4;
        Tick(false); Ticks(false, 5);
        Check(vr.Take() == "none " + Set + "@0" && !input.Active && error == 0, "no sets refused: the set drops to priority 0, which takes no input from games, and no more calls");
        vr.ReleaseError = 0;

        // SteamVR closes while a tool is open: its connection is gone, the set with it.
        Tick(true); vr.Take();
        input.Forget();
        Ticks(true, 5);
        Check(vr.Take() == "" && !input.Active, "SteamVR closes while a tool is open: nothing is called on the gone connection, nothing taken until SteamVR Input accepts the manifest again");
        input.Register(Set, Confirm, Back);
        Tick(true); Tick(false);
        Check(vr.Take() == on + " none" && !input.Active, "on the next connection: active while a tool is open, given back when it closes");

        // The app closes while a tool is open (HeadsetOverlays.Dispose): given back, and no tick after it takes it again.
        Tick(true); vr.Take();
        int released = input.Release(vr);
        input.Forget();
        Ticks(true, 5);
        Check(released == 0 && vr.Take() == "none" && !input.Active, "The app closes while a tool is open: the set is given back and no later tick takes it again");
    }

    static void ToolInputBindings()
    {
        var files = HeadsetOverlays.ActionFiles();
        var json = new JavaScriptSerializer();
        var manifest = (Dictionary<string, object>)json.DeserializeObject(files["actions.json"]);
        var urls = ((object[])manifest["default_bindings"]).Cast<Dictionary<string, object>>().Select(b => (string)b["binding_url"]).ToList();
        Check(urls.Count == 3 && urls.All(files.ContainsKey), "the manifest names three default binding files (Index, Touch, Vive wands), all written with it");
        var actions = ((object[])manifest["actions"]).Cast<Dictionary<string, object>>().ToDictionary(a => (string)a["name"]);
        Check(actions.Keys.OrderBy(k => k).SequenceEqual(new[] { "/actions/dreamaireye/in/back", "/actions/dreamaireye/in/confirm" }),
              "the manifest has two actions, confirm and back: no calibration action any more");

        var inputs = new List<string>(); var outputs = new HashSet<string>();
        foreach (var url in urls)
        {
            var bindings = (Dictionary<string, object>)((Dictionary<string, object>)json.DeserializeObject(files[url]))["bindings"];
            foreach (Dictionary<string, object> source in (object[])((Dictionary<string, object>)bindings["/actions/dreamaireye"])["sources"])
            {
                string path = (string)source["path"]; inputs.Add(path.Substring(path.LastIndexOf('/') + 1));
                foreach (Dictionary<string, object> i in ((Dictionary<string, object>)source["inputs"]).Values) outputs.Add((string)i["output"]);
            }
        }
        var allowed = new[] { "a", "b", "x", "y", "trigger", "application_menu" };
        Check(inputs.Count == 12 && inputs.All(allowed.Contains),
              "the defaults take A and B (X and Y), a wand's trigger and menu button, on each hand: no system button, grip, thumbstick or trackpad (" + string.Join(", ", inputs.Distinct()) + ")");
        Check(outputs.SetEquals(new[] { "/actions/dreamaireye/in/confirm", "/actions/dreamaireye/in/back" }), "they bind confirm and back only");
    }
}
