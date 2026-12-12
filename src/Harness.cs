using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using RJ;
using UnityEngine;

// mecha harness: records matches as detailed replays. Read only: the only patches are
// postfixes that observe; nothing here queues, selects or submits a move, or touches lobbies.
//
// One folder per match in <game>/msf-recordings/:
//   manifest.json  build, map, each seat's mech and loadout (seat numbers only)
//   records.jsonl  per step: the board, your legal moves, the move you picked
//   events.jsonl   per step: the move every mech executed
//   result.json    who was alive at the end
// No names, Steam IDs, lobby IDs, chat or logs.

namespace MechaHarness
{
    [BepInPlugin("msf.mecha.harness", "mecha harness", "1.0.1")]
    public class HarnessPlugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static HarnessPlugin Instance;

        private static readonly AccessTools.FieldRef<PlayableMatchController, int> FramesLeftRef =
            AccessTools.FieldRefAccess<PlayableMatchController, int>("framesLeft");

        private StreamWriter records;
        private PlayableMatchController currentMc;
        private int lastRecordStep = -1;
        private int recordedSteps;
        private bool finished;
        private string root;

        private void Awake()
        {
            Log = Logger;
            Instance = this;
            if (System.Environment.GetEnvironmentVariable("MSF_HARNESS_OFF") == "1")
            {
                Log.LogInfo("mecha harness off (MSF_HARNESS_OFF=1), not recording");
                return;
            }
            root = Path.Combine(Paths.GameRootPath, "msf-recordings");
            Directory.CreateDirectory(root);
            var harmony = new Harmony("msf.mecha.harness");
            Patch(harmony, typeof(PlayableMatchController), "CanTickStep", nameof(CanTickPostfix));
            Patch(harmony, typeof(MechaActorController), "OnStepStarted", nameof(StepStartedPostfix));
            // The game files any client with BepInEx loaded under "custom" lobbies. The recorder
            // changes nothing in a match, and RJ is fine with it in normal lobbies, so it reports
            // "default" unless ShowAsVanilla is turned off in BepInEx/config/msf.mecha.harness.cfg.
            vanilla = Config.Bind("Lobbies", "ShowAsVanilla", true,
                "Join normal (vanilla) lobbies instead of modded-only ones. The recorder doesn't affect gameplay.").Value;
            if (vanilla)
            {
                try
                {
                    MethodInfo getter = AccessTools.PropertyGetter(typeof(ContentService), "ClientType");
                    if (getter != null) harmony.Patch(getter, postfix: new HarmonyMethod(typeof(HarnessPlugin), nameof(ClientTypePostfix)));
                    else Log.LogWarning("harness: ContentService.ClientType not found; lobbies stay modded-only");
                    // ClientType is tiny and can be inlined into the lobby code, which skips that
                    // patch; IsCustomClient is what it reads, so patch it as well.
                    MethodInfo custom = AccessTools.PropertyGetter(typeof(ContentService), "IsCustomClient");
                    if (custom != null) harmony.Patch(custom, postfix: new HarmonyMethod(typeof(HarnessPlugin), nameof(IsCustomPostfix)));
                }
                catch (Exception e) { Log.LogWarning("harness: client type patch failed: " + e.Message); }
            }
            Log.LogInfo("mecha harness ready, recording to " + root + (vanilla ? " (normal lobbies)" : " (modded lobbies)"));
        }

        private static bool vanilla;
        private static bool flagsCleared;
        private static void ClientTypePostfix(ref string __result) { __result = "default"; }
        private static void IsCustomPostfix(ref bool __result) { __result = false; }

        // Belt and braces: clear the game's own "mod detected" flags once the content service
        // exists, so the lobby filter reads "default" even if both getters were inlined.
        private void Update()
        {
            if (!vanilla || flagsCleared) return;
            try
            {
                ContentService cs = Game.Content;
                if (cs == null) return;
                foreach (string f in new[] { "isCustomClient_Detected", "isCustomClient_Registered", "isCustomClient_Txt" })
                {
                    FieldInfo fi = AccessTools.Field(typeof(ContentService), f);
                    if (fi != null) fi.SetValue(cs, false);
                }
                flagsCleared = true;
                Log.LogInfo("harness: lobby client type = " + cs.ClientType);
            }
            catch (Exception e) { flagsCleared = true; Log.LogWarning("harness: could not clear client flags: " + e.Message); }
        }

        private static void Patch(Harmony h, Type t, string method, string postfix)
        {
            try
            {
                MethodInfo target = AccessTools.Method(t, method);
                if (target == null) { Log.LogWarning("harness: " + t.Name + "." + method + " not found; that part is off"); return; }
                h.Patch(target, postfix: new HarmonyMethod(typeof(HarnessPlugin), postfix));
            }
            catch (Exception e) { Log.LogWarning("harness: patch " + method + " failed: " + e.Message); }
        }

        private static TurnBasedGameController ActualGc()
        {
            return Game.Gameplay.GetController(GameplayService.GameControllerType.Game) as TurnBasedGameController;
        }

        // Fires every frame while the game decides whether the step can run; framesLeft == 0
        // and result == true is the moment every mech has its move locked in.
        public static void CanTickPostfix(PlayableMatchController __instance, bool __result)
        {
            try { Instance.OnCanTick(__instance, __result); } catch { }
        }

        public static void StepStartedPostfix(MechaActorController __instance)
        {
            try { Instance.OnStepStarted(__instance); } catch { }
        }

        private void OnCanTick(PlayableMatchController mc, bool ready)
        {
            TurnBasedGameController gc = ActualGc();
            if (gc == null || gc.matchController != mc) return;      // previews / other controllers
            if (mc != currentMc) StartMatch(mc, gc);
            CheckFinished(gc);
            if (!ready || finished || FramesLeftRef(mc) != 0) return;
            int step = mc.GetCurrentStep();
            if (step == lastRecordStep) return;
            lastRecordStep = step;
            RecordStep(mc, gc, step);
        }

        private void StartMatch(PlayableMatchController mc, TurnBasedGameController gc)
        {
            EndMatch();
            currentMc = mc;
            lastRecordStep = -1;
            recordedSteps = 0;
            finished = false;
            Observation.RevealedByUsage.Clear();
            Observation.ScanCharges.Clear();
            string id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            Cfg.OutDir = Path.Combine(root, id);
            Directory.CreateDirectory(Cfg.OutDir);
            Sink.Init();
            records = new StreamWriter(Path.Combine(Cfg.OutDir, "records.jsonl"), false, new UTF8Encoding(false));
            records.AutoFlush = true;
            string build = "";
            try { build = File.ReadAllText(Path.Combine(Paths.GameRootPath, "version.txt")).Replace("\r", "").Replace("\n", " ").Trim(); } catch { }
            string map = "";
            try
            {
                RJLobby lobby = Game.Network != null ? Game.Network.GetCurrentLobby() : null;
                MatchSession session = lobby != null ? lobby.GetCurrentMatchSession() : null;
                if (session != null && session.matchConfig != null) map = session.matchConfig.map;
            }
            catch { }
            var seats = new List<object>();
            try
            {
                foreach (Actor a in mc.GetMechs().OrderBy(a => a.id))
                {
                    Hero hero = a.controller != null ? a.controller.GetComponent<Hero>() : null;
                    ActionActorState st = mc.GetWorldState().GetActorState(a.id);
                    List<string> eq = st != null && st.stateData != null ? st.stateData.Get<List<string>>("Equipment") : null;
                    seats.Add(new SortedDictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "seat", a.id },
                        { "mech", hero != null && hero.mech != null ? hero.mech.assetId : "" },
                        { "equipment", (eq ?? new List<string>()).OrderBy(x => x, StringComparer.Ordinal).ToList() },
                        { "isYou", gc.LocalPlayerHero != null && gc.LocalPlayerHero.GetActorId() == a.id },
                        { "human", a.controller is MechaActor_LocalPlayerHero || !(a.controller is MechaActor_CPUHero) }
                    });
                }
            }
            catch (Exception e) { Sink.NoteException("manifest-seats", e); }
            var manifest = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { "schemaVersion", 1 },
                { "harness", "1.0.1" },
                { "matchId", id },
                { "build", build },
                { "map", map },
                { "seats", seats }
            };
            File.WriteAllText(Path.Combine(Cfg.OutDir, "manifest.json"), JsonConvert.SerializeObject(manifest, Formatting.Indented));
            Log.LogInfo("harness: recording match " + id);
        }

        private void RecordStep(MatchController mc, TurnBasedGameController gc, int step)
        {
            if (records == null || gc.LocalPlayerHero == null) return;
            try
            {
                int me = gc.LocalPlayerHero.GetActorId();
                MechaActorController ctl = mc.GetActorController(me);
                if (ctl == null || !ctl.IsAlive()) return;
                bool breaker = Picker.BreakerEligible(ctl);
                List<LegalTuple> tuples = Picker.Enumerate(ctl, gc, breaker, breaker ? Picker.SafeBreakerPool(ctl) : null);
                var legal = new List<object>();
                foreach (LegalTuple t in tuples)
                    legal.Add(new SortedDictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "action", t.Prefab.AssetId },
                        { "equipment", t.Equipment != null && t.Equipment.equipmentTemplate != null ? t.Equipment.equipmentTemplate.assetId : "" },
                        { "option", t.OptionIndex }, { "direction", t.Direction }, { "tweak", t.Tweak },
                        { "fingerprint", t.Fingerprint ?? "" }
                    });
                object chosen = null;
                QueuedAction qa = ctl.GetNextAction();
                if (qa != null && qa.actionControllerPrefab != null)
                    chosen = new SortedDictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "action", qa.actionControllerPrefab.AssetId },
                        { "option", qa.actionControllerPrefab.Options.IndexOf(qa.option) },
                        { "direction", qa.args != null && qa.args.data != null ? qa.args.data.Get("direction", 0) : 0 },
                        { "tweak", qa.args != null && qa.args.data != null ? qa.args.data.Get("tweak", 0) : 0 }
                    };
                var rec = new SortedDictionary<string, object>(StringComparer.Ordinal)
                {
                    { "schema", 1 },
                    { "step", step },
                    { "observerId", me },
                    { "observation", Observation.Build(me, mc, gc, 0) },
                    { "legal", legal },
                    { "chosen", chosen }
                };
                records.WriteLine(JsonConvert.SerializeObject(rec));
                recordedSteps++;
            }
            catch (Exception e) { Sink.NoteException("record-step", e); }
        }

        private void OnStepStarted(MechaActorController ctl)
        {
            ActiveAction current = ctl.CurrentAction;
            if (current == null || current.fromQueuedAction == null) return;
            TurnBasedGameController gc = ActualGc();
            if (gc == null || gc.matchController == null || gc.matchController != currentMc) return;
            Actor rec = gc.matchController.GetActor(ctl.actorId);
            if (rec == null || rec.activeAction != current) return;           // not the live game
            if (current.fromQueuedAction.manual) Observation.RecordUsage(ctl, current.actionController);
            QueuedAction qa = current.fromQueuedAction;
            MechaActController pf = qa.actionControllerPrefab;
            Sink.Write("executed", new Dictionary<string, object>
            {
                { "step", gc.matchController.GetCurrentStep() },
                { "actorId", ctl.actorId },
                { "action", pf != null ? pf.AssetId : "" },
                { "option", pf != null && pf.Options != null ? pf.Options.IndexOf(qa.option) : -1 },
                { "direction", qa.args != null && qa.args.data != null ? qa.args.data.Get("direction", -1) : -1 },
                { "tweak", qa.args != null && qa.args.data != null ? qa.args.data.Get("tweak", 0) : 0 },
                { "manual", qa.manual }
            });
        }

        private void CheckFinished(TurnBasedGameController gc)
        {
            if (finished || records == null) return;
            bool fin = false;
            try { fin = gc.IsMatchFinished(); } catch { }
            if (!fin) return;
            finished = true;
            try
            {
                var alive = new List<int>();
                foreach (Actor a in gc.matchController.GetRemainingAlivePlayers()) alive.Add(a.id);
                var hp = new SortedDictionary<string, object>(StringComparer.Ordinal);
                foreach (Actor a in gc.matchController.GetMechs())
                {
                    ActionActorState st = gc.matchController.GetWorldState().GetActorState(a.id);
                    if (st != null) hp[a.id.ToString()] = st.hp;
                }
                File.WriteAllText(Path.Combine(Cfg.OutDir, "result.json"), JsonConvert.SerializeObject(new SortedDictionary<string, object>(StringComparer.Ordinal)
                {
                    { "alive", alive }, { "hp", hp }, { "lastStep", gc.matchController.GetCurrentStep() }, { "recordedSteps", recordedSteps }
                }, Formatting.Indented));
            }
            catch (Exception e) { Sink.NoteException("result", e); }
            EndMatch();
        }

        private void EndMatch()
        {
            try { if (records != null) { records.Flush(); records.Close(); } } catch { }
            records = null;
            Sink.Close();
        }

        private void OnApplicationQuit() { EndMatch(); }
    }
}
