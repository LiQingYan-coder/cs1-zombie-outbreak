// Zombie Outbreak 丧尸爆发 —— 城市天际线1 mod（2026-12-19，为本机 1.21.2-f5 写）
//
// 看得出谁是丧尸（不改模型，用游戏自带的机制）：
//   1. 丧尸本人被染成尸绿色：CitizenInstance 原版就有 CustomColor 标志 + m_color 字段，
//      渲染时 RenderInstance → CitizenAI.GetColor 会读它（反射核过 1.21.2 的 IL）。另补一个 GetColor 后缀兜底。
//   2. 丧尸脚下画红圈：挂在 NetManager.EndOverlayImpl 上画叠加层（IMT 也挂这里，证明能补）。
//   3. 点开市民信息：名字前加「丧尸·」，状态写「丧尸：游荡猎食中」。
//   4. 附近的人会惊慌奔跑：用原版灾难时的 Panicking 标志，是游戏自带的惊慌动画。
// 机制：街上咬人 → 潜伏期（会生病、自己去医院，在医院熬过潜伏期=治愈）→ 尸变；
//       丧尸会挑附近有人的楼走过去，进楼后感染楼里的人再出来；楼附近有运转中的警察局会被击毙（灵车来拉）。
// 依赖：Harmony（CitizenHarmony）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml.Serialization;
using System.Globalization;
using System.Text;
using CitiesHarmony.API;
using ColossalFramework;
using ColossalFramework.IO;
using ColossalFramework.Math;
using ColossalFramework.UI;
using HarmonyLib;
using ICities;
using UnityEngine;

namespace ZombieOutbreak
{
    // 设置页控件（2026-12-19）：原版滑块标签宽度很窄，长文字会换行压到滑块上（用户截图「挤到一起了」）。
    // 统一：标签只放「（」之前的短标题 + 当前值，括号里的说明放鼠标悬停提示；标签不换行；下拉框加宽。
    static class UIx
    {
        static void Split(string s, out string main, out string tip)
        {
            int i = s.IndexOf('（'); if (i < 0) i = s.IndexOf('(');
            if (i > 0) { main = s.Substring(0, i).TrimEnd(); tip = s.Substring(i).Trim('（', '）', '(', ')', ' '); } else { main = s; tip = ""; }
        }
        static void Wide(UILabel l) { if (l == null) return; l.wordWrap = false; l.autoSize = true; }
        public static object Slider(UIHelperBase g, string label, float min, float max, float step, float val, OnValueChanged cb)
        {
            string main, tip; Split(label, out main, out tip);
            string fmt = step < 0.1f ? "0.00" : step < 1f ? "0.0" : "0";
            UILabel lbl = null;
            var sl = g.AddSlider(main, min, max, step, val, v => { cb(v); if (lbl != null) lbl.text = main + "　【" + v.ToString(fmt) + "】"; }) as UISlider;
            if (sl != null)
            {
                sl.tooltip = tip.Length > 0 ? tip : main;
                lbl = sl.parent != null ? sl.parent.Find<UILabel>("Label") : null;
                if (lbl != null) { Wide(lbl); lbl.text = main + "　【" + val.ToString(fmt) + "】"; lbl.tooltip = sl.tooltip; }
            }
            return sl;
        }
        public static object Check(UIHelperBase g, string label, bool val, OnCheckChanged cb)
        {
            string main, tip; Split(label, out main, out tip);
            var c = g.AddCheckbox(main, val, cb) as UICheckBox;
            if (c != null) { if (tip.Length > 0) c.tooltip = tip; Wide(c.label); }
            return c;
        }
        public static object Drop(UIHelperBase g, string label, string[] opts, int sel, OnDropdownSelectionChanged cb)
        {
            var d = g.AddDropdown(label, opts, sel, cb) as UIDropDown;
            if (d != null) { d.width = 560f; d.listWidth = 560; }
            return d;
        }
    }

    public class Mod : IUserMod
    {
        public string Name => "Zombie Outbreak 丧尸爆发 0.7.20";
        public string Description => "丧尸咬人传染、闯楼、警察击毙、医院治疗。Ctrl+Shift+Z 开面板，Ctrl+Shift+S 在镜头处爆发。";

        public void OnEnabled() { Settings.Load(); HarmonyHelper.DoOnHarmonyReady(Patches.Apply); }
        public void OnDisabled() { if (HarmonyHelper.IsHarmonyInstalled) Patches.Remove(); }

        // 0.7.13：回调一律读写当前 Settings.I（原来捕获局部变量，Settings.I 被换掉后第一次点不生效）
        static Settings s => Settings.I;

        public void OnSettingsUI(UIHelperBase helper)
        {
            var core = helper.AddGroup("丧尸爆发 · 核心选项（改完即时生效）");
            UIx.Slider(core, "一次爆发的零号病人数", 1f, 50f, 1f, s.SpawnCount, v => { s.SpawnCount = v; Settings.Save(); });
            UIx.Slider(core, "丧尸速度（真实步速下老人约 0.54，青壮年约 0.8）", 0.2f, 1.2f, 0.02f, s.ZombieSpeed, v => { s.ZombieSpeed = v; Settings.Save(); });
            UIx.Slider(core, "进入吸附半径后被抓住的几率 %（每次判定）", 1f, 100f, 1f, s.GrabPct, v => { s.GrabPct = v; Settings.Save(); });
            UIx.Slider(core, "被抓住后：当场咬死 %", 0f, 100f, 5f, s.GrabKillPct, v => { s.GrabKillPct = v; Settings.Save(); });
            UIx.Slider(core, "被抓住后：当场尸变 %（剩下的是抓伤逃脱）", 0f, 100f, 5f, s.GrabTurnPct, v => { s.GrabTurnPct = v; Settings.Save(); });
            UIx.Slider(core, "围在楼外时破门的几率 %（约每 5 秒判一次）", 0f, 50f, 0.5f, s.BreachPct, v => { s.BreachPct = v; Settings.Save(); });
            UIx.Slider(core, "每天自动爆发几率 %（0=只手动）", 0f, 50f, 1f, s.AutoOutbreakPct, v => { s.AutoOutbreakPct = v; Settings.Save(); });
            UIx.Slider(core, "新手（手枪）命中率 %", 5f, 100f, 5f, s.HitLv1, v => { s.HitLv1 = v; Settings.Save(); });
            UIx.Check(core, "音效（尖叫、惊呼、枪声、破门）", s.Sound, b => { s.Sound = b; Settings.Save(); });
            // 0.7.16（用户 2026-12-22「小人逃跑的时候配上人们惊呼的声音，算定一个几率」）
            UIx.Slider(core, "开始逃跑时惊呼的几率 %（每人掷一次；声音是 mod 目录 Sounds 里的 .wav，可自己加）", 0f, 100f, 1f, s.FleeShoutPct, v => { s.FleeShoutPct = v; Settings.Save(); });
            // 0.7.16（用户 2026-12-22「警察局附近的人都会往警察局跑，不论什么类型、什么 size」）
            UIx.Slider(core, "附近有警察局时，逃跑的人往警察局跑（范围，米；0=关）", 0f, 1000f, 25f, s.RefugeRadius, v => { s.RefugeRadius = v; Settings.Save(); });
            UIx.Slider(core, "丧尸换目标时追去「有人躲进去的警察局」的几率 %", 0f, 100f, 5f, s.LurePct, v => { s.LurePct = v; Settings.Save(); });
            UIx.Slider(core, "丧尸能察觉到有人躲进警察局的距离（米）", 100f, 3000f, 50f, s.LureRadius, v => { s.LureRadius = v; Settings.Save(); });
            UIx.Slider(core, "抓伤逃脱后多久又会被丧尸抓（模拟帧，60≈1秒；默认 300=5 秒）", 0f, 3600f, 30f, s.WoundRegrabFrames, v => { s.WoundRegrabFrames = v; Settings.Save(); });
            UIx.Check(core, "对话气泡（警员喊话、路人呼救、丧尸低吼）", s.Bubbles, b => { s.Bubbles = b; Settings.Save(); });
            UIx.Check(core, "头顶显示文字提示（围攻中/被抓/死亡/已报警）", s.ShowLabels, b => { s.ShowLabels = b; Settings.Save(); });
            UIx.Check(core, "显示全部高级选项（勾上后重新打开这个设置页才会出现）", s.ShowAdvanced, b => { s.ShowAdvanced = b; Settings.Save(); });
            var tools = helper.AddGroup("工具");
            tools.AddButton("面板位置和大小复位（拖丢了时用）", () => { s.PanelX = 80f; s.PanelY = 120f; s.PanelW = 340f; s.PanelH = 600f; s.PanelCollapsed = false; Settings.Save(); ZPanel.ResetPos(); });
            tools.AddButton("把当前疫情写进日志", () => Debug.Log(Z.Summary()));
            if (!s.ShowAdvanced) return;
            var adv = helper.AddGroup("高级选项");
            UIx.Slider(adv, "破门后：楼里每个人被咬的几率 %", 0f, 100f, 1f, s.InvadePct, v => { s.InvadePct = v; Settings.Save(); });
            UIx.Slider(adv, "楼里被咬（未死）的人多久尸变（模拟帧，约 60 帧 = 1 秒常速）", 600f, 12000f, 200f, s.IncubationFrames, v => { s.IncubationFrames = v; Settings.Save(); });
            UIx.Slider(adv, "近距离吸附半径（米）", 1f, 10f, 0.5f, s.GrabRadius, v => { s.GrabRadius = v; Settings.Save(); });
            UIx.Slider(adv, "抓伤后多久尸变（模拟帧；这段时间内送进医院就能救）", 1200f, 30000f, 300f, s.WoundFrames, v => { s.WoundFrames = v; Settings.Save(); });
            UIx.Slider(adv, "医院治疗抓伤需要多久（模拟帧）", 60f, 6000f, 60f, s.TreatFrames, v => { s.TreatFrames = v; Settings.Save(); });
            UIx.Slider(adv, "丧尸专注一个目标多久就换（模拟帧）", 300f, 6000f, 100f, s.AttentionFrames, v => { s.AttentionFrames = v; Settings.Save(); });
            UIx.Slider(adv, "换目标时去凑尸群的几率 %", 0f, 100f, 5f, s.HordePct, v => { s.HordePct = v; Settings.Save(); });
            UIx.Slider(adv, "能察觉到同伴的距离（米）", 20f, 300f, 10f, s.HordeRadius, v => { s.HordeRadius = v; Settings.Save(); });
            UIx.Slider(adv, "破门后：被咬的人里当场咬死的比例 %", 0f, 100f, 5f, s.KillPct, v => { s.KillPct = v; Settings.Save(); });
            UIx.Slider(adv, "丧尸追人的视野半径（米）", 20f, 300f, 10f, s.HuntRadius, v => { s.HuntRadius = v; Settings.Save(); });
            UIx.Check(adv, "丧尸附近的楼自动报警（派警车）", s.PoliceDispatch, b => { s.PoliceDispatch = b; Settings.Save(); });
            UIx.Slider(adv, "每名警员弹药（发）", 5f, 100f, 1f, s.PoliceAmmo, v => { s.PoliceAmmo = v; Settings.Save(); });
            UIx.Slider(adv, "警车停稳后瞄准多久才开第一枪（模拟帧，60≈1秒）", 0f, 600f, 10f, s.AimFrames, v => { s.AimFrames = v; Settings.Save(); });
            UIx.Slider(adv, "两枪之间的间隔（模拟帧）", 10f, 240f, 5f, s.ShotFrames, v => { s.ShotFrames = v; Settings.Save(); });
            UIx.Slider(adv, "一次停车交火最长多久就放弃继续走（模拟帧）", 300f, 6000f, 100f, s.EngageMaxFrames, v => { s.EngageMaxFrames = v; Settings.Save(); });
            UIx.Slider(adv, "同一片区域最多几辆警车停车交火（其余照常行驶）", 1f, 8f, 1f, s.CarsPerScene, v => { s.CarsPerScene = v; Settings.Save(); });
            UIx.Slider(adv, "「同一片区域」的半径（米）", 30f, 300f, 10f, s.SceneRadius, v => { s.SceneRadius = v; Settings.Save(); });
            UIx.Slider(adv, "报警合并：这个距离内已经报过警就不再报（米）", 0f, 500f, 10f, s.ReportMerge, v => { s.ReportMerge = v; Settings.Save(); });
            UIx.Slider(adv, "熟练（手枪）命中率 %", 5f, 100f, 5f, s.HitLv2, v => { s.HitLv2 = v; Settings.Save(); });
            UIx.Slider(adv, "精英（步枪）命中率 %", 5f, 100f, 5f, s.HitLv3, v => { s.HitLv3 = v; Settings.Save(); });
            UIx.Slider(adv, "击毙几只升为「熟练」", 1f, 100f, 1f, s.KillsLv2, v => { s.KillsLv2 = v; Settings.Save(); });
            UIx.Slider(adv, "击毙几只升为「精英」并换步枪", 2f, 200f, 1f, s.KillsLv3, v => { s.KillsLv3 = v; Settings.Save(); });
            UIx.Slider(adv, "步枪射程（米；手枪射程见上面「警员开枪的射程」）", 10f, 80f, 1f, s.RifleRange, v => { s.RifleRange = v; Settings.Save(); });
            UIx.Slider(adv, "警员之间开枪的随机错开（模拟帧）", 0f, 60f, 2f, s.ShotJitter, v => { s.ShotJitter = v; Settings.Save(); });
            UIx.Slider(adv, "警员下车后的搜索范围（米，以警车为中心）", 40f, 400f, 10f, s.SearchRadius, v => { s.SearchRadius = v; Settings.Save(); });
            UIx.Slider(adv, "警员离警车最远多少米就回来（米）", 60f, 500f, 10f, s.LeashRadius, v => { s.LeashRadius = v; Settings.Save(); });
            UIx.Slider(adv, "丢失目标后继续搜索多久才收队（模拟帧，60≈1秒）", 120f, 3600f, 60f, s.SearchFrames, v => { s.SearchFrames = v; Settings.Save(); });
            UIx.Slider(adv, "收队离开后多久内不再为远处丧尸停车（模拟帧）", 0f, 6000f, 100f, s.LeaveCooldown, v => { s.LeaveCooldown = v; Settings.Save(); });
            UIx.Slider(adv, "每辆警车下车的警员人数", 1f, 4f, 1f, s.OfficersPerCar, v => { s.OfficersPerCar = v; Settings.Save(); });
            UIx.Check(adv, "警车自带警员（警局在岗的人不够时，用车上的警员补齐，同原版出警；关掉 = 只派警局在岗的人）", s.CarCrew, b => { s.CarCrew = b; Settings.Save(); });
            UIx.Slider(adv, "警员开枪的射程（米，手枪）", 5f, 40f, 1f, s.ShootDist, v => { s.ShootDist = v; Settings.Save(); });
            UIx.Slider(adv, "警员步行速度（丧尸默认 0.6）", 0.4f, 1.6f, 0.05f, s.OfficerSpeed, v => { s.OfficerSpeed = v; Settings.Save(); });
            UIx.Slider(adv, "警察局楼顶开枪射程（米）", 0f, 150f, 5f, s.StationRange, v => { s.StationRange = v; Settings.Save(); });
            UIx.Check(adv, "抓伤者躲进楼后自动呼叫救护车（不让他自己走去医院）", s.CallAmbulance, b => { s.CallAmbulance = b; Settings.Save(); });
            UIx.Check(adv, "上班路上被吓跑的人，跑完接着去上班（关掉 = 就近躲进别的楼，下次出门要等约 1.5 游戏小时）", s.ResumeCommute, b => { s.ResumeCommute = b; Settings.Save(); });
            UIx.Slider(adv, "警察局楼顶开枪命中率 %", 5f, 100f, 5f, s.PoliceHitPct, v => { s.PoliceHitPct = v; Settings.Save(); });
            UIx.Slider(adv, "警车发现丧尸并停车的距离（米）", 10f, 150f, 5f, s.PoliceRange, v => { s.PoliceRange = v; Settings.Save(); });
            UIx.Slider(adv, "躲在楼里的丧尸：附近有警局时被清除的几率 %（每次检查）", 0f, 100f, 1f, s.PoliceKillPct, v => { s.PoliceKillPct = v; Settings.Save(); });
            UIx.Slider(adv, "躲在楼里的丧尸：警局作用半径（米）", 100f, 1500f, 50f, s.PoliceRadius, v => { s.PoliceRadius = v; Settings.Save(); });
            UIx.Slider(adv, "感染者+丧尸上限", 50f, 20000f, 50f, s.MaxCount, v => { s.MaxCount = v; Settings.Save(); });
            UIx.Check(adv, "丧尸染成黑色", s.Tint, b => { s.Tint = b; Settings.Save(); });
            UIx.Slider(adv, "红圈大小（米）", 1f, 12f, 0.5f, s.RingSize, v => { s.RingSize = v; Settings.Save(); });
            UIx.Check(adv, "丧尸脚下画红圈", s.Rings, b => { s.Rings = b; Settings.Save(); });
            UIx.Slider(adv, "最多同时显示几个文字提示", 5f, 200f, 5f, s.LabelMax, v => { s.LabelMax = v; Settings.Save(); });
            UIx.Slider(adv, "文字提示显示距离（米，离镜头）", 100f, 3000f, 50f, s.LabelDistance, v => { s.LabelDistance = v; Settings.Save(); });
            UIx.Slider(adv, "逃跑惊呼最短间隔（秒）", 0.1f, 5f, 0.1f, s.FleeShoutGap, v => { s.FleeShoutGap = v; Settings.Save(); });
            UIx.Slider(adv, "尖叫/惨叫最短间隔（秒）", 0.5f, 15f, 0.5f, s.ScreamGap, v => { s.ScreamGap = v; Settings.Save(); });
            UIx.Slider(adv, "音效音量", 0f, 1f, 0.05f, s.Volume, v => { s.Volume = v; Settings.Save(); });
            UIx.Slider(adv, "能听到的最远距离上限（米，从镜头看着的地面点算）", 50f, 2000f, 50f, s.SoundDistance, v => { s.SoundDistance = v; Settings.Save(); });
            UIx.Slider(adv, "可听范围随镜头缩放（镜头拉近听的范围就小；倍数 × 镜头距离）", 0.1f, 2f, 0.05f, s.SoundZoom, v => { s.SoundZoom = v; Settings.Save(); });
            UIx.Check(adv, "只听屏幕里发生的事", s.SoundOnScreen, b => { s.SoundOnScreen = b; Settings.Save(); });
            UIx.Check(adv, "面板里显示事件播报（点一条可跳过去看）", s.ShowFeed, b => { s.ShowFeed = b; Settings.Save(); });
            UIx.Check(adv, "路人也冒气泡（人多时会很密）", s.CivBubbles, b => { s.CivBubbles = b; Settings.Save(); });
            UIx.Slider(adv, "气泡停留（秒）", 1f, 6f, 0.5f, s.BubbleSeconds, v => { s.BubbleSeconds = v; Settings.Save(); });
            UIx.Slider(adv, "同时最多几个气泡", 5f, 100f, 5f, s.BubbleMax, v => { s.BubbleMax = v; Settings.Save(); });
            UIx.Check(adv, "警员头顶也挂「警员」文字（默认只画蓝圈）", s.LabelOfficers, b => { s.LabelOfficers = b; Settings.Save(); });
            UIx.Slider(adv, "成年人每次逃跑摔倒的几率 %（默认 1.5；老人 ×3，小孩 ×2）", 0f, 20f, 0.5f, s.FallPct, v => { s.FallPct = v; Settings.Save(); });
            UIx.Slider(adv, "摔倒后爬起来要多久（模拟帧）", 30f, 600f, 10f, s.FallFrames, v => { s.FallFrames = v; Settings.Save(); });
            UIx.Check(adv, "人群看到丧尸会四散逃跑", s.Flee, b => { s.Flee = b; Settings.Save(); });
            UIx.Slider(adv, "同时逃跑人数上限", 50f, 3000f, 50f, s.FleeMax, v => { s.FleeMax = v; Settings.Save(); });
            UIx.Check(adv, "街上的尸体交给旁边的楼，由灵车按普通死者收走（关 = 算死在他家里）", s.CorpseToBuilding, b => { s.CorpseToBuilding = b; Settings.Save(); });
            UIx.Slider(adv, "尸体在街上躺多久（秒，默认 15）", 0f, 300f, 5f, s.CorpseSeconds, v => { s.CorpseSeconds = v; Settings.Save(); });
            UIx.Check(adv, "（关掉逃跑时）附近的人原地惊慌", s.Panic, b => { s.Panic = b; Settings.Save(); });
            UIx.Check(adv, "潜伏期的人在信息面板里显示「已感染」", s.ShowInfected, b => { s.ShowInfected = b; Settings.Save(); });
            UIx.Check(adv, "记录行为追踪日志（给开发排查用，写到 ZombieTrace 文件夹）", s.Trace, b => { s.Trace = b; Settings.Save(); });
        }
    }

    public class Settings
    {
        public float InvadePct = 25f, IncubationFrames = 3000f, PoliceKillPct = 20f, PoliceRadius = 500f;
        public float KillPct = 40f, HuntRadius = 80f;
        public float PoliceAmmo = 20f, PoliceHitPct = 70f, PoliceRange = 50f, RingSize = 4f, AimFrames = 90f, ShotFrames = 40f, EngageMaxFrames = 3600f;
        public bool CallAmbulance = true;
        public bool ResumeCommute = true;   // 0.7.12
        public bool CarCrew = true;   // 0.7.18 警车自带警员
        public float ShootDist = 18f, OfficerSpeed = 0.9f, StationRange = 40f, OfficersPerCar = 2f, BubbleSeconds = 2.5f, BubbleMax = 30f;
        public bool Bubbles = true, CivBubbles = true, LabelOfficers = false;
        public float HitLv1 = 30f, HitLv2 = 50f, HitLv3 = 75f, KillsLv2 = 10f, KillsLv3 = 25f, RifleRange = 35f, ShotJitter = 20f;
        public float SearchRadius = 120f, LeashRadius = 160f, SearchFrames = 600f, LeaveCooldown = 1200f;
        public bool Trace = true;
        public int SettingsVersion = 0;
        public float CarsPerScene = 2f, SceneRadius = 80f, ReportMerge = 150f, FallPct = 1.5f, FallFrames = 150f;
        public bool PoliceDispatch = true, Flee = true, ShowAdvanced = false;
        public bool ShowLabels = true, ShowFeed = true, Sound = true, PanelCollapsed = false;
        public float PanelX = 80f, PanelY = 120f, PanelW = 340f, PanelH = 600f;
        public float Volume = 0.6f, SoundDistance = 400f, ScreamGap = 3f, SoundZoom = 0.5f;
        public bool SoundOnScreen = true;
        public float FleeShoutPct = 15f, FleeShoutGap = 0.6f, RefugeRadius = 300f, LurePct = 70f, LureRadius = 800f, WoundRegrabFrames = 300f;   // 0.7.17：5 秒（用户 12-22）   // 0.7.16 惊呼几率 / 惊呼间隔 / 逃向警局范围
        public float LabelMax = 40f, LabelDistance = 700f;
        public float BreachPct = 4f, AttentionFrames = 900f, HordePct = 45f, HordeRadius = 80f;
        public float FleeMax = 500f, CorpseSeconds = 15f;
        public bool CorpseToBuilding = true;
        public float ZombieSpeed = 0.6f, GrabRadius = 3.5f, GrabPct = 35f, GrabKillPct = 25f, GrabTurnPct = 25f, WoundFrames = 7200f, TreatFrames = 900f;
        public float ZombieLifeFrames = 40000f, SpawnCount = 5f, MaxCount = 3000f, AutoOutbreakPct = 0f;
        public bool Tint = true, Rings = true, Panic = true, ShowInfected = false;
        public static Settings I = new Settings();
        static string FilePath => Path.Combine(DataLocation.localApplicationData, "ZombieOutbreak.xml");
        public static void Load()
        {
            try { if (File.Exists(FilePath)) using (var r = new StreamReader(FilePath)) I = (Settings)new XmlSerializer(typeof(Settings)).Deserialize(r); }
            catch (Exception e) { Debug.LogWarning("[Zombie] 读设置失败，用默认值: " + e.Message); I = new Settings(); }
            Migrate();
        }
        const int CurrentVersion = 9;
        // 改了默认值时在这里登记「旧默认 → 新默认」：用户没动过（还等于旧默认）的才换，动过的保留
        static void Migrate()
        {
            var s = I; if (s.SettingsVersion >= CurrentVersion) return;
            void M(ref float f, float oldDef, float newDef, string name) { if (Mathf.Approximately(f, oldDef)) { f = newDef; Debug.Log($"[Zombie] 设置迁移：{name} {oldDef} → {newDef}"); } }
            M(ref s.CorpseSeconds, 10f, 15f, "尸体停留"); M(ref s.CorpseSeconds, 60f, 15f, "尸体停留");
            M(ref s.ShootDist, 12f, 18f, "警员射程");
            M(ref s.FallPct, 4f, 1.5f, "摔倒几率");
            M(ref s.EngageMaxFrames, 1500f, 3600f, "最长交火");
            M(ref s.GrabKillPct, 40f, 25f, "咬死比例");
            M(ref s.GrabTurnPct, 50f, 25f, "尸变比例");
            M(ref s.WoundRegrabFrames, 1800f, 300f, "抓伤后再被抓的冷却");
            s.SettingsVersion = CurrentVersion; Save();
        }
        public static void Save()
        {
            try { using (var w = new StreamWriter(FilePath)) new XmlSerializer(typeof(Settings)).Serialize(w, I); }
            catch (Exception e) { Debug.LogWarning("[Zombie] 存设置失败: " + e.Message); }
            ZTrace.SnapSettings(true);
        }
    }

    // ---------------- 行为追踪日志 ----------------
    // 每行一个 JSON：{"f":模拟帧,"gt":"游戏时间","e":"事件",...}。写到 %LOCALAPPDATA%\Colossal Order\Cities_Skylines\ZombieTrace\trace_<时间>.jsonl
    // 用 scripts\trace_story.py 翻成按警车分组的时间线（模拟人眼看到了什么）。
    public static class ZTrace
    {
        static readonly object L = new object(); static StreamWriter w; static uint lastFlush;
        public static string FilePath = "";
        static readonly CultureInfo CI = CultureInfo.InvariantCulture;
        public static void Open()
        {
            lock (L)
            {
                try
                {
                    Close();
                    var dir = Path.Combine(DataLocation.localApplicationData, "ZombieTrace"); Directory.CreateDirectory(dir);
                    FilePath = Path.Combine(dir, "trace_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".jsonl");
                    w = new StreamWriter(FilePath, false, new UTF8Encoding(false));
                    lastFlushTicks = DateTime.UtcNow.Ticks;
                }
                catch (Exception e) { Debug.LogWarning("[Zombie] 追踪日志打不开: " + e.Message); w = null; }
            }
            // 0.7.19（用户 2026-12-25「维护一个 log，记录所有 mod 的行为」）：mod 自己的 [Zombie] 游戏日志行和
            // 栈里带 ZombieOutbreak 的异常也抄一份进追踪日志。output_log.txt 每次启动游戏都会被覆盖，这里不会。
            try { Application.logMessageReceivedThreaded -= OnUnityLog; Application.logMessageReceivedThreaded += OnUnityLog; } catch { }
            Debug.Log("[Zombie] 行为追踪日志：" + FilePath);
            SnapSettings(false);
        }
        public static void Close()
        {
            try { Application.logMessageReceivedThreaded -= OnUnityLog; } catch { }
            lock (L) { try { if (w != null) { w.Flush(); w.Close(); } } catch { } w = null; }
        }
        static void OnUnityLog(string msg, string stack, LogType type)
        {
            try
            {
                if (w == null || msg == null) return;
                bool ours = msg.StartsWith("[Zombie]");
                bool crash = (type == LogType.Exception || type == LogType.Error) && stack != null && stack.Contains("ZombieOutbreak");
                if (!ours && !crash) return;
                string lv = type == LogType.Log ? "info" : type == LogType.Warning ? "warn" : "error";
                string m = msg.Length > 4000 ? msg.Substring(0, 4000) : msg;
                string st = (type == LogType.Log || stack == null) ? "" : ",\"stack\":" + S(stack.Length > 2000 ? stack.Substring(0, 2000) : stack);
                E("log", "\"lv\":\"" + lv + "\",\"msg\":" + S(m) + st);
            }
            catch { }
        }
        // 暂停时模拟帧不动，按帧刷新会让暂停期间点的按钮一直卡在缓冲里；主线程每 2 秒真实时间刷一次
        static long lastFlushTicks;
        public static void FlushIfDue()
        {
            long now = DateTime.UtcNow.Ticks; if (now - lastFlushTicks < 2 * TimeSpan.TicksPerSecond) return;
            lastFlushTicks = now; lock (L) { try { if (w != null) w.Flush(); } catch { } }
        }
        // 设置改动：每次存设置时和上一份比，记下改了哪几项（面板位置/大小/折叠不记，拖面板会刷屏）
        static readonly Dictionary<string, string> lastSettings = new Dictionary<string, string>();
        public static void SnapSettings(bool diff)
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var fi in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (fi.Name.StartsWith("Panel")) continue;
                    object v = fi.GetValue(Settings.I);
                    string s = v is float ? ((float)v).ToString("0.###", CI) : v is bool ? ((bool)v ? "true" : "false") : Convert.ToString(v, CI);
                    string old;
                    if (diff && lastSettings.TryGetValue(fi.Name, out old) && old != s)
                        sb.Append(sb.Length > 0 ? "," : "").Append("{\"k\":\"" + fi.Name + "\",\"from\":" + S(old) + ",\"to\":" + S(s) + "}");
                    if (!diff) sb.Append(sb.Length > 0 ? "," : "").Append("\"" + fi.Name + "\":" + S(s));
                    lastSettings[fi.Name] = s;
                }
                if (!diff) E("settings", "\"all\":{" + sb + "}");
                else if (sb.Length > 0) E("setting_change", "\"changes\":[" + sb + "]");
            }
            catch { }
        }
        public static void E(string evt, string fields = "")
        {
            if (w == null || !Settings.I.Trace) return;
            uint f; string gt, dt; bool night;
            // gt = 日历时间（游戏里的日期时钟，走得很慢）；dt = 昼夜时钟（天色、市民作息看的是这个），两者在 CS1 里是分开的
            try { var sm = Singleton<SimulationManager>.instance; f = sm.m_currentFrameIndex; gt = sm.m_currentGameTime.ToString("HH:mm:ss"); float h = sm.m_currentDayTimeHour; dt = ((int)h).ToString("00") + ":" + ((int)((h % 1f) * 60)).ToString("00"); night = sm.m_isNightTime; } catch { f = 0; gt = ""; dt = ""; night = false; }
            lock (L)
            {
                try
                {
                    if (w == null) return;
                    w.WriteLine("{\"f\":" + f + ",\"gt\":\"" + gt + "\",\"dt\":\"" + dt + "\",\"night\":" + (night ? "true" : "false") + ",\"e\":\"" + evt + "\"" + (fields.Length > 0 ? "," + fields : "") + "}");
                    if (f - lastFlush > 120 || f < lastFlush) { w.Flush(); lastFlush = f; }
                }
                catch { }
            }
        }
        public static string P(Vector3 p) => "[" + p.x.ToString("0.0", CI) + "," + p.z.ToString("0.0", CI) + "]";
        public static string N(float v) => v.ToString("0.0", CI);
        public static string S(string v)
        {
            var sb = new StringBuilder("\"");
            foreach (char ch in v ?? "")
            {
                if (ch == '"') sb.Append("\\\""); else if (ch == '\\') sb.Append("\\\\");
                else if (ch == '\n') sb.Append("\\n"); else if (ch == '\r') sb.Append("\\r"); else if (ch == '\t') sb.Append("\\t");
                else if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4")); else sb.Append(ch);
            }
            return sb.Append('"').ToString();
        }
    }

    // ---------------- 疫情状态与模拟 ----------------
    public static class Z
    {
        public const byte Infected = 1, Zombie = 2;
        public class Rec { public byte Stage; public uint Until; public uint NextAct; public bool Wounded; public uint TreatStart; public bool AmbLogged; }

        internal static readonly object Lock = new object();
        internal static readonly Dictionary<uint, Rec> Recs = new Dictionary<uint, Rec>();
        static readonly Dictionary<ushort, uint> panicUntil = new Dictionary<ushort, uint>();
        static readonly List<uint> keys = new List<uint>();
        static readonly List<ushort> tmpInst = new List<ushort>();
        internal static volatile ushort[] ZombieInstances = new ushort[0];
        internal static volatile ushort[] ZombieBuildings = new ushort[0];
        internal static volatile ushort[] WoundedInstances = new ushort[0];
        internal static volatile ushort[] SiegedBuildings = new ushort[0];
        internal static ushort[] CorpseList() { try { return new List<ushort>(corpseUntil.Keys).ToArray(); } catch { return new ushort[0]; } }
        internal static ushort[] GrabList() { try { return new List<ushort>(grabbedBy.Keys).ToArray(); } catch { return new ushort[0]; } }
        static readonly List<ushort> tmpSiege = new List<ushort>();
        public static int Breaches; static Vector3[] lastZPos = new Vector3[0];
        static readonly List<ushort> tmpWound = new List<ushort>();
        // 按实体 ID 索引：1=街上丧尸（移动由本 mod 接管），2=被抓住的人（原地定住），3=逃跑中，4=尸体（倒地）
        internal static readonly byte[] InstState = new byte[65536];
        internal static readonly uint[] InstCitizen = new uint[65536];
        internal static readonly Vector3[] ChaseDest = new Vector3[65536];
        internal static readonly uint[] LastMove = new uint[65536];
        internal static readonly float[] FleeSpeed = new float[65536];
        internal static readonly ushort[] Refuge = new ushort[65536];   // 0.7.16 逃跑者要去的警察局（0=没有，照旧背对丧尸跑）
        static readonly Dictionary<uint, KeyValuePair<ushort, uint>> refugeCheck = new Dictionary<uint, KeyValuePair<ushort, uint>>();   // 市民 → (警局, 何时核对进没进门)
        static readonly List<uint> tmpRef = new List<uint>();
        internal static int RefugeRuns, RefugeIn, RefugeMiss, LureTrips, PoliceBreaches;
        internal static readonly HashSet<ushort> LureStations = new HashSet<ushort>();   // 有幸存者往里躲的警察局：吸引丧尸
        static readonly List<ushort> tmpLure = new List<ushort>();
        static readonly Dictionary<ushort, uint> noCrewUntil = new Dictionary<ushort, uint>();   // 0.7.16 派不出警员的警车：这段时间内不再停车
        static readonly Dictionary<ushort, uint> fleeUntil = new Dictionary<ushort, uint>();
        static readonly Dictionary<ushort, uint> fleeStart = new Dictionary<ushort, uint>();
        static readonly Dictionary<ushort, uint> corpseUntil = new Dictionary<ushort, uint>();
        internal static readonly uint[] FallUntil = new uint[65536];
        internal static readonly Quaternion[] LieRot = new Quaternion[65536];
        static readonly uint[] FallAt = new uint[65536];   // 这次逃跑会在哪一帧摔倒（0 = 不摔）
        public static int Falls;
        public static int Fled, Corpses;
        static readonly Dictionary<ushort, uint> grabUntil = new Dictionary<ushort, uint>();   // 猎物实体 → 结算帧
        internal static readonly Dictionary<ushort, ushort> grabbedBy = new Dictionary<ushort, ushort>(); // 猎物实体 → 丧尸实体
        static readonly Dictionary<uint, uint> escaped = new Dictionary<uint, uint>();         // 挣脱的市民 → 冷却到期帧
        static readonly Dictionary<uint, uint> invadeCd = new Dictionary<uint, uint>();
        static readonly List<ushort> clearInst = new List<ushort>();
        static readonly List<ushort> prevInst = new List<ushort>();
        public static readonly List<Vector4> DeathMarks = new List<Vector4>();   // xyz=位置 w=帧
        // 速度标定：普通行人每模拟帧走多少米 / 他的 m_walkSpeed
        public static float MetersPerFramePerSpeed = 0.06f; public static bool Calibrated;
        static readonly Dictionary<ushort, Vector4> calib = new Dictionary<ushort, Vector4>();
        public static int Grabs, GrabKills, GrabTurns, GrabEscapes, Shots, Reports;
        public static readonly List<Shot> ShotList = new List<Shot>();
        public struct Shot { public Vector3 A, B; public uint F; public bool Hit; }
        static readonly Dictionary<ushort, int> ammo = new Dictionary<ushort, int>();
        static readonly Dictionary<ushort, uint> shotCd = new Dictionary<ushort, uint>();
        internal static readonly bool[] Engaged = new bool[65536];
        static readonly Dictionary<ushort, List<ushort>> carOfficers = new Dictionary<ushort, List<ushort>>();   // 警车 → 下车的警员实体
        static readonly Dictionary<ushort, Vector3> carFace = new Dictionary<ushort, Vector3>();   // 警车 → 丧尸方向（车横过来挡）
        internal static readonly Vector3[] Post = new Vector3[65536];   // 警员的掩体位置
        static readonly Dictionary<ushort, uint> leftUntil = new Dictionary<ushort, uint>();   // 警车收队后的冷却
        static readonly Dictionary<ushort, uint> leftAt = new Dictionary<ushort, uint>();
        static readonly Dictionary<ushort, Vector3> lastSeen = new Dictionary<ushort, Vector3>();
        static readonly Dictionary<ushort, uint> lastSeenAt = new Dictionary<ushort, uint>();
        static readonly Dictionary<ushort, uint> snapAt = new Dictionary<ushort, uint>();
        internal static readonly byte[] OffMode = new byte[65536];      // 1 接近 2 射击 3 搜索 4 回车
        static readonly ushort[] OffTgt = new ushort[65536];
        static readonly Vector3[] OffLastPos = new Vector3[65536];
        static readonly uint[] OffLastMoveCheck = new uint[65536];
        internal static readonly bool[] GrabWasOfficer = new bool[65536];
        public static int Rescued, Dismounts, ResumedCommute;
        public class Cop { public uint Cit; public string Name = ""; public int Kills, Shots, Hits, Saves; public bool Dead;
            // 0.7.10 去向追踪（用户 2026-12-20：为什么会有警察「已不在城市」）：市民记录被游戏释放后只剩编号，所以每 256 帧记一次最后状态（不进存档）
            public string Gone; public bool LastDead, LastHomeBad, LastZombie, BittenInside; public int LastAge = -1; }
        internal static readonly Dictionary<uint, Cop> Cops = new Dictionary<uint, Cop>();
        static uint curShooter;
        internal static readonly string[] LvName = { "", "新手·手枪", "熟练·手枪", "精英·步枪" };
        internal static Cop CopOf(uint k) { Cop c; lock (Cops) { if (!Cops.TryGetValue(k, out c)) { c = new Cop { Cit = k, Name = CName(k) }; Cops[k] = c; } } return c; }
        internal static int LevelOf(Cop c) => c.Kills >= (int)Settings.I.KillsLv3 ? 3 : c.Kills >= (int)Settings.I.KillsLv2 ? 2 : 1;
        static float HitOf(int lv) => lv == 3 ? Settings.I.HitLv3 : lv == 2 ? Settings.I.HitLv2 : Settings.I.HitLv1;
        static float RangeOf(int lv) => lv == 3 ? Settings.I.RifleRange : Settings.I.ShootDist;
        internal static Cop[] CopTop() { lock (Cops) { var l = new List<Cop>(Cops.Values); l.Sort((a, b) => b.Kills != a.Kills ? b.Kills - a.Kills : b.Hits - a.Hits); return l.ToArray(); } }
        static readonly string[] ModeName = { "?", "接近", "射击", "搜索", "回车" };
        static readonly int[] offAmmo = new int[65536]; static readonly uint[] offCd = new uint[65536];
        internal static Vector3 FaceOf(ushort v) { Vector3 d; return carFace.TryGetValue(v, out d) ? d : Vector3.zero; }
        internal static ushort[] OfficerList() { try { var l = new List<ushort>(); foreach (var x in new List<List<ushort>>(carOfficers.Values)) l.AddRange(x); return l.ToArray(); } catch { return new ushort[0]; } }
        public static int OfficersOut;          // 警车停车交火中（由 PoliceCarAI 补丁刹停）
        static readonly Dictionary<ushort, ushort> engTarget = new Dictionary<ushort, ushort>();
        static readonly Dictionary<ushort, uint> engStart = new Dictionary<ushort, uint>();
        internal static volatile Vector3[] EngagedCarPos = new Vector3[0];   // 停车交火的警车位置：吸引丧尸
        static readonly Dictionary<ushort, uint> copBiteCd = new Dictionary<ushort, uint>();
        public static int CopsKilled, CopsTurned;
        internal static readonly Dictionary<ushort, uint> CopDownUntil = new Dictionary<ushort, uint>();   // 警员遇袭的车 → 头顶提示到期帧
        static readonly Dictionary<ushort, uint> reportCd = new Dictionary<ushort, uint>();
        static readonly List<ushort> tmpBld = new List<ushort>();
        static uint nextDiag, nextBeat; public static int OverlayCalls;
        public static int Bitten;
        public static int TotalInfected, Cured, Killed, Decayed, Turned;
        // 0.7.11 红色警报（替换原「封城」按钮，用户 2026-12-20）：开着时城市服务员工不分班次全员到岗、到了就留岗；
        // 由「缺人停工」mod 按名字反射读取（ZombieOutbreak.Z.RedAlert），两个 mod 互不依赖、谁没装都不报错
        public static bool RedAlert;
        // 给「缺人停工」反射用：这个市民此刻是丧尸（丧尸不算员工）。两个 mod 都在模拟线程上调，不加锁
        public static bool IsZombie(uint k) { Rec r; return Recs.TryGetValue(k, out r) && r.Stage == Zombie; }
        public static bool Loaded;
        static uint lastAutoCheck;
        static readonly Color32 ZombieColor = new Color32(22, 22, 22, 255);
        static Randomizer rnd = new Randomizer(20261219);

        static bool Roll(float pct) => rnd.Int32(10000u) < (int)(pct * 100f);

        public static byte StageOf(uint citizen)
        {
            if (citizen == 0) return 0;
            lock (Lock) { Rec r; return Recs.TryGetValue(citizen, out r) ? r.Stage : (byte)0; }
        }

        public struct Snd { public int Kind; public Vector3 Pos; }   // 0 尖叫 1 枪声 2 破门 3 惨叫
        public static readonly List<Snd> Sounds = new List<Snd>();
        internal static void Sound(int kind, Vector3 pos) { if (!Settings.I.Sound) return; lock (Sounds) { if (Sounds.Count < 32) Sounds.Add(new Snd { Kind = kind, Pos = pos }); } }
        internal static ushort[] FleeList() { try { return new List<ushort>(fleeUntil.Keys).ToArray(); } catch { return new ushort[0]; } }
        public struct Bub { public ushort Inst; public uint Cit; public string Text; public uint Until; public byte Kind; }   // Kind 0 警员 1 路人 2 丧尸
        public static readonly List<Bub> Bubbles = new List<Bub>();
        static readonly string[] CopShout = { "开火！", "压住它们！", "瞄准头部！", "别让它靠近！", "换弹掩护我！" };
        static readonly string[] CopKill = { "目标倒地！", "解决一个！", "干掉了！" };
        static readonly string[] CivFlee = { "救命！", "快跑！！", "那是什么东西？！", "别过来！" };
        static readonly string[] ZomGrowl = { "呃……", "吼——", "嗬……嗬……" };
        internal static void Say(ushort inst, string text, byte kind)
        {
            if (!Settings.I.Bubbles || inst == 0) return;
            if (kind == 1 && !Settings.I.CivBubbles) return;
            uint now = Singleton<SimulationManager>.instance.m_currentFrameIndex;
            uint cit = Singleton<CitizenManager>.instance.m_instances.m_buffer[inst].m_citizen;
            lock (Bubbles)
            {
                Bubbles.RemoveAll(b => b.Inst == inst || now > b.Until);
                if (Bubbles.Count >= (int)Settings.I.BubbleMax) return;
                Bubbles.Add(new Bub { Inst = inst, Cit = cit, Text = text, Until = now + (uint)(Settings.I.BubbleSeconds * 60f), Kind = kind });
            }
        }
        static string Pick(string[] a) => a[rnd.Int32((uint)a.Length)];
        public struct Ev { public string Text; public Vector3 Pos; public string When; public Color Col; public InstanceID Id; }
        public static readonly List<Ev> Events = new List<Ev>();
        internal static readonly Dictionary<ushort, uint> ReportedUntil = new Dictionary<ushort, uint>();
        internal static volatile ushort[] ReportedBuildings = new ushort[0];
        internal static readonly Color EvRed = new Color(1f, 0.35f, 0.35f), EvOrange = new Color(1f, 0.7f, 0.3f), EvBlue = new Color(0.5f, 0.75f, 1f), EvGreen = new Color(0.5f, 1f, 0.5f), EvGray = new Color(0.85f, 0.85f, 0.85f);
        internal static void Log(string text, Vector3 pos, Color col) => Log(text, pos, col, InstanceID.Empty);
        internal static void Log(string text, Vector3 pos, Color col, InstanceID id)
        {
            string when;
            try { when = Singleton<SimulationManager>.instance.m_currentGameTime.ToString("HH:mm"); } catch { when = ""; }
            lock (Events) { Events.Add(new Ev { Text = text, Pos = pos, When = when, Col = col, Id = id }); if (Events.Count > 60) Events.RemoveAt(0); }
            // 0.7.19：面板上的事件播报只留最近 60 条，这里每条都落进追踪日志
            string kind = col == EvRed ? "red" : col == EvOrange ? "orange" : col == EvBlue ? "blue" : col == EvGreen ? "green" : col == EvGray ? "gray" : "other";
            ZTrace.E("ev", "\"text\":" + ZTrace.S(text) + ",\"pos\":" + ZTrace.P(pos) + ",\"col\":\"" + kind + "\"" + (id.IsEmpty ? "" : ",\"id\":\"" + id.Type + ":" + id.Index + "\""));
        }
        static string CName(uint k) { try { return Singleton<CitizenManager>.instance.GetCitizenName(k) ?? "市民"; } catch { return "市民"; } }
        static string BName(ushort b)
        {
            try
            {
                string n = Singleton<BuildingManager>.instance.GetBuildingName(b, InstanceID.Empty) ?? "";
                if (n.Length == 0 || n.StartsWith("BUILDING_TITLE")) return "一处设施";   // 缺本地化的内部名
                return n;
            }
            catch { return "一栋楼"; }
        }

        public static byte InstStateOfCitizen(uint citizen)
        {
            if (citizen == 0) return 0;
            ushort i = Singleton<CitizenManager>.instance.m_citizens.m_buffer[citizen].m_instance;
            return i != 0 && InstCitizen[i] == citizen ? InstState[i] : (byte)0;
        }

        public static bool IsWounded(uint citizen)
        {
            lock (Lock) { Rec r; return Recs.TryGetValue(citizen, out r) && r.Wounded; }
        }

        public static string Summary()
        {
            int inf = 0, zom = 0;
            lock (Lock) foreach (var r in Recs.Values) { if (r.Stage == Zombie) zom++; else inf++; }
            return $"[Zombie] 疫情：丧尸 {zom}，潜伏 {inf}，累计感染 {TotalInfected}，尸变 {Turned}，治愈 {Cured}，咬死 {Bitten}，击毙 {Killed}，自然倒下 {Decayed}，红色警报={(RedAlert ? "开" : "关")}";
        }

        static void Infect(uint k, uint frame, float incubation = -1f)
        {
            if (Recs.Count >= (int)Settings.I.MaxCount || Recs.ContainsKey(k)) return;
            Recs[k] = new Rec { Stage = Infected, Until = frame + (uint)(incubation < 0 ? Settings.I.IncubationFrames : incubation) };
            TotalInfected++;
        }

        public static int Wounded, Treated;
        internal static void Wound(uint k, uint frame)
        {
            if (Recs.Count >= (int)Settings.I.MaxCount) return;
            Rec r;
            if (!Recs.TryGetValue(k, out r)) { r = new Rec { Stage = Infected }; Recs[k] = r; TotalInfected++; }
            if (r.Stage != Infected) return;
            r.Wounded = true; r.Until = frame + (uint)Settings.I.WoundFrames;
            Singleton<CitizenManager>.instance.m_citizens.m_buffer[k].Sick = true;   // 生病 → 进楼后原版会叫救护车/自己去医院
            Wounded++;
        }

        static void MakeZombie(uint k, uint frame)
        {
            Rec r;
            if (!Recs.TryGetValue(k, out r)) { if (Recs.Count >= (int)Settings.I.MaxCount) return; r = new Rec(); Recs[k] = r; TotalInfected++; }
            r.Stage = Zombie; r.Until = frame + (uint)Settings.I.ZombieLifeFrames; r.NextAct = frame + 64;
            var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
            cits[k].Sick = false;
            Turned++;
        }

        // 主模拟：每 8 帧跑一次（模拟线程）
        public static void Tick()
        {
            if (!Loaded) return;
            var sm = Singleton<SimulationManager>.instance;
            uint frame = sm.m_currentFrameIndex;
            if ((frame & 7) != 0) return;
            var cm = Singleton<CitizenManager>.instance;
            var cits = cm.m_citizens.m_buffer;
            var insts = cm.m_instances.m_buffer;
            var s = Settings.I;

            lock (Lock)
            {
                // 自动爆发：大约每 4096 帧掷一次
                if (s.AutoOutbreakPct > 0 && frame - lastAutoCheck > 4096)
                {
                    lastAutoCheck = frame;
                    if (Roll(s.AutoOutbreakPct / 6f)) SpawnNear(RandomBuildingPos(), (int)s.SpawnCount, frame);
                }

                keys.Clear(); keys.AddRange(Recs.Keys);
                tmpInst.Clear(); tmpBld.Clear(); tmpWound.Clear(); tmpSiege.Clear();
                { var za = ZombieInstances; var zp = new Vector3[za.Length]; for (int q = 0; q < za.Length; q++) zp[q] = insts[za[q]].GetLastFramePosition(); lastZPos = zp; } int dIn = 0, dNone = 0, dVeh = 0;
                foreach (var id in keys)
                {
                    Rec r; if (!Recs.TryGetValue(id, out r)) continue;
                    if ((cits[id].m_flags & Citizen.Flags.Created) == 0 || cits[id].Dead) { Recs.Remove(id); continue; }

                    if (r.Stage == Infected)
                    {
                        ushort hb2 = cits[id].CurrentLocation != Citizen.Location.Moving ? cits[id].GetBuildingByLocation() : (ushort)0;
                        bool inHospital = hb2 != 0 && IsHospital(hb2);
                        if (inHospital)
                        {
                            if (r.TreatStart == 0) r.TreatStart = frame;
                            if (frame - r.TreatStart >= (uint)Settings.I.TreatFrames) { Recs.Remove(id); cits[id].Sick = false; Cured++; if (r.Wounded) { Treated++; Log($"{CName(id)} 在医院获救", Singleton<BuildingManager>.instance.m_buildings.m_buffer[hb2].m_position, EvGreen); } continue; }
                        }
                        if (r.Wounded && !inHospital && s.CallAmbulance && cits[id].m_vehicle == 0)
                        {
                            ushort ci = cits[id].m_instance;
                            if (hb2 != 0 && frame >= r.NextAct)
                            {
                                // 在楼里：呼叫救护车（原版病人流程：Sick 原因的外发需求，医院派车来接）
                                r.NextAct = frame + 600;
                                var bpos = Singleton<BuildingManager>.instance.m_buildings.m_buffer[hb2].m_position;
                                var offer = default(TransferManager.TransferOffer);
                                offer.Priority = 7; offer.Citizen = id; offer.Position = bpos; offer.Amount = 1; offer.Active = false;
                                Singleton<TransferManager>.instance.AddOutgoingOffer(TransferManager.TransferReason.Sick, offer);
                                if (!r.AmbLogged) { r.AmbLogged = true; var bid = InstanceID.Empty; bid.Building = hb2; Log($"{CName(id)} 在「{BName(hb2)}」等救护车", bpos, EvOrange, bid); }
                            }
                            else if (hb2 == 0 && ci != 0 && InstState[ci] == 0 && frame >= r.NextAct)
                            {
                                // 在街上自己往医院走：改成就近进楼等车
                                r.NextAct = frame + 300;
                                ushort tb = insts[ci].m_targetBuilding;
                                if (tb != 0 && IsHospital(tb) && (Singleton<BuildingManager>.instance.m_buildings.m_buffer[tb].m_position - insts[ci].GetLastFramePosition()).sqrMagnitude > 150f * 150f)
                                {
                                    ushort hide = NearestBuilding(insts[ci].GetLastFramePosition(), 60f);
                                    var ci2 = insts[ci].Info;
                                    if (hide != 0 && ci2 != null && ci2.m_citizenAI != null) { try { ci2.m_citizenAI.SetTarget(ci, ref insts[ci], hide); } catch { } }
                                }
                            }
                        }
                        if (r.Wounded && cits[id].m_vehicle != 0 && frame >= r.Until && frame < r.Until + 3000) { }   // 已经在救护车上：多给 3000 帧
                        else if (frame >= r.Until && !inHospital) { if (r.Wounded) Log($"{CName(id)} 没能及时送医，尸变了", cits[id].m_instance != 0 ? insts[cits[id].m_instance].GetLastFramePosition() : Vector3.zero, EvRed); MakeZombie(id, frame); }   // 在医院里的人不会尸变
                        else if (frame >= r.Until + 6000 && inHospital) MakeZombie(id, frame);   // 医院里拖太久也救不回来
                        else if (!cits[id].Sick && cits[id].m_vehicle == 0) cits[id].Sick = true;   // 生病 → 原版会自己找医院
                        if (r.Wounded && cits[id].m_instance != 0 && cits[id].m_vehicle == 0) tmpWound.Add(cits[id].m_instance);
                        continue;
                    }

                    // ---- 丧尸 ----
                    ushort inst = cits[id].m_instance;
                    if (cits[id].m_vehicle != 0)
                    {
                        // 骑自行车的人尸变：扔掉车（丧尸不会骑车）
                        ushort bv = cits[id].m_vehicle; var vbuf2 = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
                        var vinf = vbuf2[bv].Info;
                        if (vinf != null && vinf.m_vehicleType == VehicleInfo.VehicleType.Bicycle)
                        {
                            try
                            {
                                cits[id].SetVehicle(id, 0, 0u);
                                Singleton<VehicleManager>.instance.ReleaseVehicle(bv);
                                if (inst != 0) insts[inst].m_flags &= ~(CitizenInstance.Flags.RidingBicycle | CitizenInstance.Flags.OnBikeLane);
                                Dismounts++; ZTrace.E("dismount", $"\"cit\":{id},\"inst\":{inst},\"bike\":{bv}");
                            }
                            catch (Exception e) { ZTrace.E("dismount_fail", $"\"cit\":{id},\"err\":{ZTrace.S(e.Message)}"); }
                        }
                    }
                    bool walking = inst != 0 && (insts[inst].m_flags & CitizenInstance.Flags.Created) != 0
                                   && (insts[inst].m_flags & CitizenInstance.Flags.InsideBuilding) == 0 && cits[id].m_vehicle == 0;
                    if (!walking)
                    {
                        if (inst == 0) dNone++; else if (cits[id].m_vehicle != 0) dVeh++; else dIn++;
                        ushort hb = cits[id].GetBuildingByLocation(); if (hb != 0 && !tmpBld.Contains(hb)) tmpBld.Add(hb);
                    }
                    if (walking)
                    {
                        tmpInst.Add(inst);
                        if (InstState[inst] != 1 || InstCitizen[inst] != id) { ChaseDest[inst] = insts[inst].GetLastFramePosition(); LastMove[inst] = 0; r.NextAct = Math.Min(r.NextAct, frame + 16); }
                        InstState[inst] = 1; InstCitizen[inst] = id;
                        if (s.Tint) { insts[inst].m_flags |= CitizenInstance.Flags.CustomColor; insts[inst].m_color = ZombieColor; }
                        Vector3 pos = insts[inst].GetLastFramePosition();
                        // 0.7.16：丧尸没有寿命，只会被打死（用户 2026-12-22）。原来到 ZombieLifeFrames 就倒地
                        ushort prey = StreetContact(id, pos, frame);
                        if (prey != 0)
                        {
                            Vector3 pp = insts[prey].GetLastFramePosition();
                            ChaseDest[inst] = pp;                                   // 直线追最近的人
                            if ((InstState[prey] == 0 || InstState[prey] == 3 || InstState[prey] == 5) && (pp - pos).sqrMagnitude < s.GrabRadius * s.GrabRadius) TryGrab(prey, inst, frame);
                        }
                        else if (EngagedCarPos.Length > 0 && NearestCar(pos, s.HuntRadius * 1.5f, out Vector3 carPos))
                        {
                            ChaseDest[inst] = carPos;   // 枪声把丧尸引过去
                        }
                        else if (frame >= r.NextAct)
                        {
                            // 注意力到期：重新挑目标 —— 凑尸群 / 有人的楼 / 漫无目的地游荡
                            r.NextAct = frame + (uint)(s.AttentionFrames * (0.6f + 0.8f * rnd.Int32(100u) / 100f));
                            Vector3 dest = pos; bool picked = false;
                            // 0.7.16：幸存者往警察局躲，丧尸跟着去 → 尸潮最后围到警局（用户 2026-12-22）
                            if (s.LurePct > 0 && LureStations.Count > 0 && Roll(s.LurePct))
                            {
                                ushort lb = NearestLure(pos, s.LureRadius);
                                if (lb != 0) { dest = Singleton<BuildingManager>.instance.m_buildings.m_buffer[lb].m_position; picked = true; LureTrips++; }
                            }
                            if (!picked && Roll(s.HordePct))
                            {
                                Vector3 sum = Vector3.zero; int n = 0; float hr2 = s.HordeRadius * s.HordeRadius;
                                foreach (var zp in lastZPos) { float d2 = (zp - pos).sqrMagnitude; if (d2 > 4f && d2 < hr2) { sum += zp; n++; } }
                                if (n > 0) { dest = sum / n; picked = true; }
                            }
                            if (!picked && Roll(40f))
                            {
                                ushort target = FindBuildingWithPeople(pos, 200f, 0);
                                if (target != 0) { dest = Singleton<BuildingManager>.instance.m_buildings.m_buffer[target].m_position; picked = true; }
                            }
                            if (!picked) { float ang = rnd.Int32(360u) * Mathf.Deg2Rad, dist = 30f + rnd.Int32(70u); dest = pos + new Vector3(Mathf.Cos(ang) * dist, 0, Mathf.Sin(ang) * dist); }
                            ChaseDest[inst] = dest;
                            if (rnd.Int32(12u) == 0) Say(inst, Pick(ZomGrowl), 2);
                        }
                        // 守在楼边：楼里有人就围着，小概率破门（看得见：楼上画圈）
                        uint cd;
                        ushort near = NearestBuilding(pos, 14f);
                        if (near != 0 && prey == 0 && CountPresent(near, 1) > 0)
                        {
                            if (!tmpSiege.Contains(near)) tmpSiege.Add(near);
                            if (!invadeCd.TryGetValue(id, out cd) || frame >= cd)
                            {
                                invadeCd[id] = frame + 300;
                                if (Roll(s.BreachPct)) { bool pol = IsPolice(near); if (pol) PoliceBreaches++; Log(pol ? $"尸潮攻破了警察局「{BName(near)}」！躲在里面的人被咬" : $"丧尸攻破了「{BName(near)}」，冲进去咬人", pos, EvRed); Sound(2, pos); Sound(0, pos); InvadeBuilding(near, id, frame); Breaches++; lock (DeathMarks) DeathMarks.Add(new Vector4(pos.x, pos.y, pos.z, frame)); }
                            }
                        }
                        // 附近的楼报警 → 原版派警车
                        if (s.PoliceDispatch && ((frame >> 3) + id) % 8 == 0) Report(pos, frame);
                        // 警局射程内：从警局开枪
                        if (((frame >> 3) + id) % 16 == 0)
                        {
                            ushort st = s.StationRange > 0 ? PoliceStationNear(pos, s.StationRange) : (ushort)0;
                            if (st != 0 && Fire(Singleton<BuildingManager>.instance.m_buildings.m_buffer[st].m_position + Vector3.up * 8f, pos, frame)) { Log("警察局开枪，击毙一只丧尸", pos, EvBlue); KillOnStreet(id, inst, pos, frame); Recs.Remove(id); Killed++; continue; }
                        }
                    }
                    else
                    {
                        ushort b = cits[id].GetBuildingByLocation();
                        if (b != 0 && cits[id].CurrentLocation != Citizen.Location.Moving && frame >= r.NextAct)
                        {
                            r.NextAct = frame + 300 + rnd.UInt32(300u);
                            var bpos = Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].m_position;
                            if (PoliceNear(bpos) && Roll(s.PoliceKillPct)) { var bid2 = InstanceID.Empty; bid2.Building = b; Log($"警察在「{BName(b)}」里清除了一只丧尸", bpos, EvBlue, bid2); Kill(id); Recs.Remove(id); Killed++; continue; }
                            InvadeBuilding(b, id, frame);
                            ushort next = FindBuildingWithPeople(bpos, 300f, b);
                            var info = cits[id].GetCitizenInfo(id);
                            var ai = info != null ? info.m_citizenAI as HumanAI : null;
                            if (next != 0 && ai != null) ai.StartMoving(id, ref cits[id], b, next);
                        }
                    }
                }
                // 上一轮是丧尸、这一轮不是的实体：清状态（丧尸进车/被释放/死亡）
                foreach (var o in prevInst) if (InstState[o] == 1 && !tmpInst.Contains(o)) InstState[o] = 0;
                prevInst.Clear(); prevInst.AddRange(tmpInst);
                ResolveGrabs(frame);
                Falling(frame);
                EndStates(frame);
                if ((frame & 255) == 0) CopWatch();
                if ((frame & 15) == 0) PoliceCars(frame);
                if (ShotList.Count > 0) lock (ShotList) ShotList.RemoveAll(x => frame > x.F + 14);
                Calibrate(frame);
                if ((frame & 4095) == 0) { escaped.Clear(); invadeCd.Clear(); reportCd.Clear(); }
                if (DeathMarks.Count > 0) lock (DeathMarks) DeathMarks.RemoveAll(d => frame > (uint)d.w + 1800);
                ZombieInstances = tmpInst.ToArray();
                WoundedInstances = tmpWound.ToArray();
                SiegedBuildings = tmpSiege.ToArray();
                if (ReportedUntil.Count > 0)
                {
                    clearInst.Clear(); foreach (var kv in ReportedUntil) if (frame >= kv.Value) clearInst.Add(kv.Key);
                    foreach (var b in clearInst) ReportedUntil.Remove(b);
                    ReportedBuildings = new List<ushort>(ReportedUntil.Keys).ToArray();
                }
                ZombieBuildings = tmpBld.ToArray();
                // 0.7.19：没疫情时也每 3600 帧（常速约 1 分钟）记一行心跳，事后能看出这段时间 mod 在跑、城里什么状态
                if (frame >= nextBeat || nextBeat - frame > 7200) { nextBeat = frame + 3600; ZTrace.E("heartbeat", $"\"recs\":{Recs.Count},\"street\":{tmpInst.Count},\"bld\":{tmpBld.Count},\"red_alert\":{(RedAlert ? "true" : "false")},\"summary\":{ZTrace.S(Summary())}"); }
                if (Recs.Count > 0 && frame >= nextDiag)
                {
                    nextDiag = frame + 1200;
                    Debug.Log($"[Zombie] 诊断：随车警员 {TempCrewMade}，逃向警局 {RefugeRuns}（进门 {RefugeIn}/没进去 {RefugeMiss}），丧尸奔向警局 {LureTrips} 次，警局被攻破 {PoliceBreaches} 次，记录 {Recs.Count}，街上丧尸 {tmpInst.Count}，在楼里 {dIn}，在车上 {dVeh}，无实体 {dNone}，有丧尸的楼 {tmpBld.Count}，叠加层已绘制 {OverlayCalls} 次，抓住 {Grabs}（咬死 {GrabKills}/尸变 {GrabTurns}/挣脱 {GrabEscapes}），破门 {Breaches}，围攻中的楼 {tmpSiege.Count}，摔倒 {Falls}，救下 {Rescued}，丢掉自行车 {Dismounts}，抓伤 {Wounded}，救治成功 {Treated}，逃跑 {Fled}（在逃 {fleeUntil.Count}，跑完继续上班 {ResumedCommute}），尸体 {Corpses}，报警 {Reports}，开枪 {Shots}，击毙 {Killed}，警员殉职 {CopsKilled}/尸变 {CopsTurned}，速度标定 {MetersPerFramePerSpeed:0.0000} 米/帧/步速{(Calibrated ? "" : "（未标定，用默认）")}");
                }

                // 惊慌到期复原
                if (panicUntil.Count > 0)
                {
                    tmpInst.Clear();
                    foreach (var kv in panicUntil) if (frame >= kv.Value) tmpInst.Add(kv.Key);
                    foreach (var p in tmpInst) { insts[p].m_flags &= ~CitizenInstance.Flags.Panicking; panicUntil.Remove(p); }
                }
            }
        }

        static void Report(Vector3 pos, uint frame)
        {
            ushort b = NearestBuilding(pos, 40f);
            if (b == 0 || Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].m_citizenUnits == 0) return;   // 水管节点这类没人的设施不报警
            uint cd; if (reportCd.TryGetValue(b, out cd) && frame < cd) return;
            reportCd[b] = frame + 512;
            // 附近已经报过警（还在有效期）：不重复报，免得把全城警车都叫来
            float m2 = Settings.I.ReportMerge * Settings.I.ReportMerge;
            if (m2 > 0) { var bsx = Singleton<BuildingManager>.instance.m_buildings.m_buffer; foreach (var kv in ReportedUntil) if (kv.Key != b && frame < kv.Value && (bsx[kv.Key].m_position - bsx[b].m_position).sqrMagnitude < m2) return; }
            var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
            bs[b].m_crimeBuffer = (ushort)Mathf.Max(bs[b].m_crimeBuffer, 2000);
            var offer = default(TransferManager.TransferOffer);
            offer.Priority = 7; offer.Building = b; offer.Position = bs[b].m_position; offer.Amount = 1;
            Singleton<TransferManager>.instance.AddOutgoingOffer(TransferManager.TransferReason.Crime, offer);
            ZTrace.E("report", $"\"bld\":{b},\"pos\":{ZTrace.P(bs[b].m_position)}");
            if (!ReportedUntil.ContainsKey(b)) { var bid = InstanceID.Empty; bid.Building = b; Log($"「{BName(b)}」发现丧尸，已报警，警车赶来中", bs[b].m_position, EvBlue, bid); }
            ReportedUntil[b] = frame + 1800;
            Reports++;
        }

        // 开一枪：画弹道，按命中率返回是否打中
        static bool Fire(Vector3 from, Vector3 to, uint frame) => Fire(from, to, frame, Settings.I.PoliceHitPct);
        static bool Fire(Vector3 from, Vector3 to, uint frame, float hitPct, bool rifle = false)
        {
            bool hit = Roll(hitPct);
            lock (ShotList) ShotList.Add(new Shot { A = from, B = to + Vector3.up * 1f, F = frame, Hit = hit });
            Sound(rifle ? 4 : 1, from);   // 0.7.11：精英步枪单独一种声音（用户 2026-12-20）
            Shots++;
            return hit;
        }

        static readonly List<Vector3> tmpCar = new List<Vector3>();
        static void PoliceCars(uint frame)
        {
            var zs = ZombieInstances;
            tmpCar.Clear();
            var vbuf = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            foreach (var kv in engStart) if (Engaged[kv.Key]) tmpCar.Add(vbuf[kv.Key].GetLastFramePosition());
            EngagedCarPos = tmpCar.ToArray();
            if (CopDownUntil.Count > 0) { clearInst.Clear(); foreach (var kv in CopDownUntil) if (frame >= kv.Value) clearInst.Add(kv.Key); foreach (var k in clearInst) CopDownUntil.Remove(k); }
            if (zs.Length == 0 && carOfficers.Count == 0 && engStart.Count == 0) return;
            var vm = Singleton<VehicleManager>.instance; var vs = vm.m_vehicles.m_buffer;
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer;
            var S = Settings.I;
            float range2 = S.PoliceRange * S.PoliceRange, sd = S.ShootDist, sd2 = sd * sd, sr2 = S.SearchRadius * S.SearchRadius, lr2 = S.LeashRadius * S.LeashRadius;
            var grabbing = new HashSet<ushort>(grabbedBy.Values);   // 正在咬人的丧尸：优先打，打死能救人
            uint size = vm.m_vehicles.m_size;
            for (ushort v = 1; v < size; v++)
            {
                if ((vs[v].m_flags & (Vehicle.Flags.Created | Vehicle.Flags.Spawned)) != (Vehicle.Flags.Created | Vehicle.Flags.Spawned))
                {
                    if ((vs[v].m_flags & Vehicle.Flags.Created) == 0 && (engStart.ContainsKey(v) || carOfficers.ContainsKey(v))) { ZTrace.E("car_gone", $"\"car\":{v}"); RecallAll(v); ResetCar(v); }
                    continue;
                }
                var info = vs[v].Info; if (info == null || !(info.m_vehicleAI is PoliceCarAI)) continue;
                var ai = (PoliceCarAI)info.m_vehicleAI;
                Vector3 vp = vs[v].GetLastFramePosition();

                List<ushort> crew;
                if (!carOfficers.TryGetValue(v, out crew))
                {
                    if (!engStart.ContainsKey(v))
                    {
                        // 刚收队：冷却期内只为贴脸（15 米）的丧尸再停车，免得「刚上车又下车」
                        // 0.7.16：派不出人的车 1 分钟内不再停车。原来冷却期内仍为 15 米内的丧尸停车 → 刹车 45 帧、派人失败、走 16 帧、又刹车，
                        // 车在原地一抖一抖（12-22 trace：deploy_fail 8150 次、car_reengage_soon 8016 次，单车最多 396 次）
                        uint nc; if (noCrewUntil.TryGetValue(v, out nc) && frame < nc) continue;
                        uint lu; bool cooling = leftUntil.TryGetValue(v, out lu) && frame < lu;
                        ushort best = NearestZombie(zs, insts, vp, cooling ? 225f : range2);
                        if (best == 0) continue;
                        int near = 0; float sc2 = S.SceneRadius * S.SceneRadius;
                        foreach (var kv in engStart) if ((vs[kv.Key].GetLastFramePosition() - vp).sqrMagnitude < sc2) near++;
                        if (near >= (int)S.CarsPerScene) continue;
                        Vector3 zp0 = insts[best].GetLastFramePosition();
                        Vector3 face = zp0 - vp; face.y = 0;
                        Engaged[v] = true; engStart[v] = frame; carFace[v] = face.sqrMagnitude > 0.01f ? face.normalized : Vector3.forward;
                        lastSeen[v] = zp0; lastSeenAt[v] = frame;
                        var vid = InstanceID.Empty; vid.Vehicle = v;
                        Log("警车发现丧尸，停车", vp, EvBlue, vid);
                        uint la; string extra = leftAt.TryGetValue(v, out la) ? $",\"since_leave\":{frame - la}" : "";
                        ZTrace.E("car_engage", $"\"car\":{v},\"pos\":{ZTrace.P(vp)},\"zombie\":{best},\"dist\":{ZTrace.N(Mathf.Sqrt(face.sqrMagnitude))},\"cooling\":{(cooling ? "true" : "false")}{extra}");
                        if (leftAt.TryGetValue(v, out la) && frame - la < 600) ZTrace.E("anomaly", $"\"kind\":\"car_reengage_soon\",\"car\":{v},\"since_leave\":{frame - la}");
                        continue;
                    }
                    uint st0 = engStart[v];
                    if (frame - st0 < 45) continue;   // 刹车（约 0.75 秒）
                    if (!SpawnCrew(v, vs, vp, frame))
                    {
                        var vid = InstanceID.Empty; vid.Vehicle = v;
                        Log(Settings.I.CarCrew ? "警车派不出警员（城市人口已到上限），警车离开" : "警局里没有在岗警员可下车，警车离开", vp, EvGray, vid);
                        ZTrace.E("deploy_fail", $"\"car\":{v},\"station\":{vs[v].m_sourceBuilding},{CrewStats(vs[v].m_sourceBuilding)}");   // 0.7.16 加在编人数分布：查「为什么派不出人」
                        Leave(v, frame, "无人可派"); noCrewUntil[v] = frame + (uint)Mathf.Max(3600f, Settings.I.LeaveCooldown * 3f); try { ai.SetTarget(v, ref vs[v], 0); } catch { }
                    }
                    continue;
                }

                // ---- 警员持枪搜索 ----
                crew.RemoveAll(o => !CrewAlive(o, insts, v));
                if (crew.Count == 0)
                {
                    var vid = InstanceID.Empty; vid.Vehicle = v;
                    Log("警员全部遇袭，警车无人", vp, EvRed, vid); CopDownUntil[v] = frame + 600;
                    ZTrace.E("car_lost", $"\"car\":{v}");
                    carOfficers.Remove(v); Leave(v, frame, "警员全部遇袭"); try { ai.SetTarget(v, ref vs[v], 0); } catch { }
                    continue;
                }
                uint st1; engStart.TryGetValue(v, out st1);
                int totalAmmo = 0, active = 0; foreach (var o in crew) totalAmmo += offAmmo[o];
                Vector3 ls; uint lsa; bool hasSeen = lastSeen.TryGetValue(v, out ls) & lastSeenAt.TryGetValue(v, out lsa);
                for (int n = 0; n < crew.Count; n++)
                {
                    ushort o = crew[n];
                    if (InstState[o] != 5) continue;   // 正被丧尸抓着
                    var cop = CopOf(InstCitizen[o]); int lv = LevelOf(cop);
                    float osd = RangeOf(lv), osd2 = osd * osd;
                    insts[o].m_flags &= ~(CitizenInstance.Flags.WaitingPath | CitizenInstance.Flags.Panicking);
                    Vector3 op = insts[o].GetLastFramePosition();
                    byte prevMode = OffMode[o];
                    // 选目标：车周围搜索范围内，先挑正在咬人的，再挑离自己最近的
                    ushort t = OffTgt[o];
                    if (t != 0 && ((insts[t].m_flags & CitizenInstance.Flags.Created) == 0 || InstState[t] != 1 || (insts[t].GetLastFramePosition() - vp).sqrMagnitude > sr2)) t = 0;
                    ushort g = PickTarget(zs, insts, op, vp, sr2, grabbing, true);
                    if (g != 0) t = g; else if (t == 0) t = PickTarget(zs, insts, op, vp, sr2, grabbing, false);
                    if ((op - vp).sqrMagnitude > lr2) t = 0;   // 跑太远了：回来
                    if (t != OffTgt[o]) { OffTgt[o] = t; if (t != 0) ZTrace.E("officer_target", $"\"car\":{v},\"off\":{o},\"z\":{t},\"dist\":{ZTrace.N((insts[t].GetLastFramePosition() - op).magnitude)},\"grabbing\":{(grabbing.Contains(t) ? "true" : "false")}"); }
                    if (t != 0 && offAmmo[o] > 0 && frame - st1 <= (uint)S.EngageMaxFrames)
                    {
                        active++;
                        Vector3 zp = insts[t].GetLastFramePosition();
                        lastSeen[v] = zp; lastSeenAt[v] = frame; ls = zp; lsa = frame; hasSeen = true;
                        float d2 = (zp - op).sqrMagnitude;
                        if (d2 > osd2 * 0.64f) { Vector3 dir = (op - zp); dir.y = 0; ChaseDest[o] = zp + (dir.sqrMagnitude > 0.01f ? dir.normalized : Vector3.forward) * osd * 0.7f; OffMode[o] = 1; }   // 追上去（警员比丧尸快）
                        else { ChaseDest[o] = op; OffMode[o] = 2; }
                        // 射程内就开枪：边走边打，不等丧尸咬完
                        if (d2 <= osd2 && frame >= offCd[o])
                        {
                            // 每人节奏不同：步枪慢一点，再加随机错开，两个人不会同一帧开枪
                            float iv = S.ShotFrames * (lv == 3 ? 1.3f : 1f);
                            offCd[o] = frame + (uint)Mathf.Max(8f, iv - S.ShotJitter * 0.4f + rnd.Int32((uint)Mathf.Max(1f, S.ShotJitter + 1f)));
                            offAmmo[o]--;
                            cop.Shots++;
                            float hp = HitOf(lv) * Mathf.Lerp(1f, 0.6f, Mathf.Clamp01(Mathf.Sqrt(d2) / osd));   // 越远越难打中
                            bool hit = Fire(op + Vector3.up * 1.4f, zp, frame, hp, lv == 3);
                            if (hit) cop.Hits++;
                            ZTrace.E("shot", $"\"car\":{v},\"off\":{o},\"lv\":{lv},\"p\":{ZTrace.N(hp)},\"z\":{t},\"dist\":{ZTrace.N(Mathf.Sqrt(d2))},\"hit\":{(hit ? "true" : "false")},\"grabbing\":{(grabbing.Contains(t) ? "true" : "false")},\"ammo\":{offAmmo[o]}");
                            if (hit)
                            {
                                uint k = insts[t].m_citizen;
                                if (k != 0 && Recs.ContainsKey(k))
                                {
                                    curShooter = InstCitizen[o];
                                    Log($"警员{cop.Name}击毙一只丧尸（第 {cop.Kills + 1} 只）", zp, EvBlue); KillOnStreet(k, t, zp, frame); Recs.Remove(k); Killed++; OffTgt[o] = 0;
                                    curShooter = 0;
                                    cop.Kills++;
                                    int nl = LevelOf(cop);
                                    if (nl != lv)
                                    {
                                        Log(nl == 3 ? $"警员{cop.Name}击毙 {cop.Kills} 只，升为精英，换装步枪" : $"警员{cop.Name}击毙 {cop.Kills} 只，升为熟练，枪法变准", op, EvGreen);
                                        Say(o, nl == 3 ? "换步枪了！" : "手感来了！", 0);
                                        ZTrace.E("officer_levelup", $"\"off\":{o},\"cit\":{cop.Cit},\"kills\":{cop.Kills},\"level\":{nl}");
                                    }
                                    else Say(o, Pick(CopKill), 0);
                                }
                            }
                            else if (rnd.Int32(4u) == 0) Say(o, Pick(CopShout), 0);
                        }
                    }
                    else if (offAmmo[o] > 0 && hasSeen && frame - lsa < (uint)S.SearchFrames && frame - st1 <= (uint)S.EngageMaxFrames)
                    {
                        // 看不见了：去最后看到丧尸的地方附近搜（每人错开几米）
                        active++;
                        float ang = n * 2.1f; ChaseDest[o] = ls + new Vector3(Mathf.Cos(ang), 0, Mathf.Sin(ang)) * 6f; OffMode[o] = 3;
                        if (prevMode != 3) Say(o, "搜索前进！", 0);
                    }
                    else { ChaseDest[o] = vp; OffMode[o] = 4; }
                    if (OffMode[o] != prevMode) ZTrace.E("officer_mode", $"\"car\":{v},\"off\":{o},\"from\":\"{ModeName[prevMode]}\",\"to\":\"{ModeName[OffMode[o]]}\",\"pos\":{ZTrace.P(op)},\"d_car\":{ZTrace.N((op - vp).magnitude)}");
                    // 卡住检测：接近/搜索模式下 5 秒几乎没动
                    if (frame - OffLastMoveCheck[o] >= 300)
                    {
                        if ((OffMode[o] == 1 || OffMode[o] == 3 || OffMode[o] == 4) && OffLastMoveCheck[o] != 0 && (op - OffLastPos[o]).sqrMagnitude < 1f && (ChaseDest[o] - op).sqrMagnitude > 9f)
                            ZTrace.E("anomaly", $"\"kind\":\"officer_stuck\",\"car\":{v},\"off\":{o},\"mode\":\"{ModeName[OffMode[o]]}\",\"pos\":{ZTrace.P(op)},\"dest\":{ZTrace.P(ChaseDest[o])}");
                        OffLastPos[o] = op; OffLastMoveCheck[o] = frame;
                    }
                }
                // 快照：每 5 秒一行，记下这辆车周围的全貌
                uint sa; if (!snapAt.TryGetValue(v, out sa) || frame >= sa)
                {
                    snapAt[v] = frame + 300;
                    int inSearch = 0; float nz = 99999f;
                    foreach (var z in zs) { if (InstState[z] != 1) continue; float d = (insts[z].GetLastFramePosition() - vp).sqrMagnitude; if (d < sr2) inSearch++; if (d < nz) nz = d; }
                    var sb = new StringBuilder();
                    foreach (var o in crew) sb.Append(sb.Length > 0 ? "," : "").Append($"{{\"off\":{o},\"mode\":\"{ModeName[OffMode[o]]}\",\"d_car\":{ZTrace.N((insts[o].GetLastFramePosition() - vp).magnitude)},\"ammo\":{offAmmo[o]},\"tgt\":{OffTgt[o]}}}");
                    ZTrace.E("car_snap", $"\"car\":{v},\"pos\":{ZTrace.P(vp)},\"dur\":{frame - st1},\"zombies_in_search\":{inSearch},\"nearest_zombie\":{ZTrace.N(Mathf.Sqrt(nz))},\"since_seen\":{(hasSeen ? frame - lsa : 0)},\"crew\":[{sb}]");
                    if (inSearch > 0 && active == 0) ZTrace.E("anomaly", $"\"kind\":\"crew_idle_with_zombies\",\"car\":{v},\"zombies_in_search\":{inSearch}");
                }
                // 收队：没人在追/搜（目标丢失超过搜索时长、弹药打光或超时），全员走回车边
                if (active == 0)
                {
                    bool allBack = true;
                    foreach (var o in crew) if (InstState[o] == 5 && (insts[o].GetLastFramePosition() - vp).sqrMagnitude > 9f) allBack = false;
                    if (allBack || frame - st1 > (uint)S.EngageMaxFrames + 900)
                    {
                        string reason = totalAmmo <= 0 ? "弹药打光" : frame - st1 > (uint)S.EngageMaxFrames ? "超时" : "附近清空";
                        var vid = InstanceID.Empty; vid.Vehicle = v;
                        Log(totalAmmo <= 0 ? "警员弹药打光，上车回局补给" : reason == "超时" ? "交火太久，警员上车离开" : "这一带搜索完毕，警员上车离开", vp, EvBlue, vid);
                        RecallAll(v); Leave(v, frame, reason);
                        if (totalAmmo <= 0) { try { ai.SetTarget(v, ref vs[v], 0); } catch { } }
                    }
                }
            }
        }

        static ushort PickTarget(ushort[] zs, CitizenInstance[] insts, Vector3 from, Vector3 car, float carR2, HashSet<ushort> grabbing, bool onlyGrabbing)
        {
            ushort best = 0; float bd = float.MaxValue;
            for (int i = 0; i < zs.Length; i++)
            {
                ushort z = zs[i]; if ((insts[z].m_flags & CitizenInstance.Flags.Created) == 0 || InstState[z] != 1) continue;
                if (onlyGrabbing && !grabbing.Contains(z)) continue;
                Vector3 zp = insts[z].GetLastFramePosition();
                if ((zp - car).sqrMagnitude > carR2) continue;
                float d2 = (zp - from).sqrMagnitude;
                if (d2 < bd) { bd = d2; best = z; }
            }
            return best;
        }

        static void Leave(ushort v, uint frame, string reason)
        {
            uint st; engStart.TryGetValue(v, out st);
            ZTrace.E("car_leave", $"\"car\":{v},\"reason\":\"{reason}\",\"dur\":{(st != 0 ? frame - st : 0)}");
            leftUntil[v] = frame + (uint)Settings.I.LeaveCooldown; leftAt[v] = frame;
            lastSeen.Remove(v); lastSeenAt.Remove(v); snapAt.Remove(v);
            ResetCar(v);
        }

        static uint nextCrewDiag;
        static void CrewDiag(ushort v, List<ushort> crew, Vector3 vp, CitizenInstance[] insts, uint frame)
        {
            if (frame < nextCrewDiag) return; nextCrewDiag = frame + 600;
            var sb = new System.Text.StringBuilder($"[Zombie] 警员诊断：车 {v} 位置 {vp}，下车 {crew.Count} 人");
            foreach (var o in crew) sb.Append($"；实体 {o} 离岗位 {(insts[o].GetLastFramePosition() - Post[o]).magnitude:0.0} 米 离车 {(insts[o].GetLastFramePosition() - vp).magnitude:0.0} 米 标志 {insts[o].m_flags}");
            Debug.Log(sb.ToString());
        }

        static bool CrewAlive(ushort o, CitizenInstance[] insts, ushort car)
        {
            bool ok = (insts[o].m_flags & CitizenInstance.Flags.Created) != 0 && insts[o].m_citizen == InstCitizen[o] && (InstState[o] == 5 || InstState[o] == 2);
            if (!ok)
            {
                ZTrace.E("officer_lost", $"\"car\":{car},\"off\":{o},\"state\":{InstState[o]}");
                uint kc = InstCitizen[o]; var cz = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
                if (kc != 0 && (cz[kc].Dead || Recs.ContainsKey(kc))) CopOf(kc).Dead = true;
            }
            if (!ok)
            {
                uint k = InstCitizen[o]; var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
                if (k != 0 && (cits[k].Dead || Recs.ContainsKey(k) || InstState[o] == 2 || InstState[o] == 4)) { CopsKilled++; Log($"警员{CName(k)}遇袭", insts[o].GetLastFramePosition(), EvRed); }
            }
            return ok;
        }

        static void ResetCar(ushort v) { Engaged[v] = false; engTarget.Remove(v); engStart.Remove(v); carFace.Remove(v); carOfficers.Remove(v); }

        static ushort NearestZombie(ushort[] zs, CitizenInstance[] insts, Vector3 p, float max2)
        {
            ushort best = 0; float bd = max2;
            for (int i = 0; i < zs.Length; i++)
            {
                ushort z = zs[i]; if ((insts[z].m_flags & CitizenInstance.Flags.Created) == 0 || InstState[z] != 1) continue;
                float d2 = (insts[z].GetLastFramePosition() - p).sqrMagnitude;
                if (d2 < bd) { bd = d2; best = z; }
            }
            return best;
        }

        // 从这辆车所属警局里找此刻在岗的警员，在车后（背对丧尸那一侧）生成他们的步行实体
        // 0.7.16（用户 2026-12-22「为什么就这么点警」）：警局在编员工此刻在哪 —— 在岗可派 / 已下车 / 在路上 / 在家 / 别处 / 死亡或感染
        static string CrewStats(ushort st)
        {
            if (st == 0) return "\"crew\":null";
            var cm = Singleton<CitizenManager>.instance; var cits = cm.m_citizens.m_buffer; var units = cm.m_units.m_buffer;
            int total = 0, ready = 0, outNow = 0, moving = 0, home = 0, other = 0, dead = 0;
            uint u = Singleton<BuildingManager>.instance.m_buildings.m_buffer[st].m_citizenUnits; int guard = 0;
            while (u != 0 && guard++ < 65536)
            {
                if ((units[u].m_flags & CitizenUnit.Flags.Work) != 0)
                    foreach (var c in new[] { units[u].m_citizen0, units[u].m_citizen1, units[u].m_citizen2, units[u].m_citizen3, units[u].m_citizen4 })
                    {
                        if (c == 0 || cits[c].m_workBuilding != st) continue;
                        total++;
                        if (cits[c].Dead || Recs.ContainsKey(c)) dead++;
                        else if (cits[c].CurrentLocation == Citizen.Location.Work && cits[c].m_instance == 0 && cits[c].m_vehicle == 0) ready++;
                        else if (cits[c].m_instance != 0 && InstState[cits[c].m_instance] == 5) outNow++;
                        else if (cits[c].CurrentLocation == Citizen.Location.Moving) moving++;
                        else if (cits[c].CurrentLocation == Citizen.Location.Home) home++;
                        else other++;
                    }
                u = units[u].m_nextUnit;
            }
            return $"\"crew\":{{\"total\":{total},\"ready\":{ready},\"out\":{outNow},\"moving\":{moving},\"home\":{home},\"other\":{other},\"dead_or_infected\":{dead}}}";
        }

        static bool SpawnCrew(ushort v, Vehicle[] vs, Vector3 vp, uint frame)
        {
            var cm = Singleton<CitizenManager>.instance; var cits = cm.m_citizens.m_buffer; var units = cm.m_units.m_buffer; var insts = cm.m_instances.m_buffer;
            ushort st = vs[v].m_sourceBuilding; if (st == 0) return false;
            var picks = new List<uint>(); int want = Mathf.Clamp((int)Settings.I.OfficersPerCar, 1, 4);
            uint u = Singleton<BuildingManager>.instance.m_buildings.m_buffer[st].m_citizenUnits; int guard = 0;
            while (u != 0 && guard++ < 65536 && picks.Count < want)
            {
                if ((units[u].m_flags & CitizenUnit.Flags.Work) != 0)
                    foreach (var c in new[] { units[u].m_citizen0, units[u].m_citizen1, units[u].m_citizen2, units[u].m_citizen3, units[u].m_citizen4 })
                        if (picks.Count < want && c != 0 && !cits[c].Dead && !Recs.ContainsKey(c) && cits[c].m_workBuilding == st && cits[c].CurrentLocation == Citizen.Location.Work && cits[c].m_instance == 0 && cits[c].m_vehicle == 0 && !picks.Contains(c)) picks.Add(c);
                u = units[u].m_nextUnit;
            }
            int need = Settings.I.CarCrew ? want - picks.Count : 0;
            for (int t = 0; t < need; t++)
            {
                var g = rnd.Int32(2u) == 0 ? Citizen.Gender.Male : Citizen.Gender.Female;
                var ginfo = cm.GetGroupCitizenInfo(ref rnd, ItemClass.Service.PoliceDepartment, g, Citizen.SubCulture.Generic, Citizen.AgePhase.Adult0);
                uint nk; if (ginfo == null || !cm.CreateCitizen(out nk, 90, rnd.Int32(256u), ref rnd, ginfo.m_gender)) break;
                TempCrew[nk] = ginfo; picks.Add(nk); TempCrewMade++;
            }
            if (picks.Count == 0) return false;
            Vector3 face = FaceOf(v); if (face == Vector3.zero) face = Vector3.forward;
            Vector3 along = Vector3.Cross(Vector3.up, face);   // 车横过来后，车身方向
            var crew = new List<ushort>();
            for (int n = 0; n < picks.Count; n++)
            {
                uint k = picks[n];
                CitizenInfo info; if (!TempCrew.TryGetValue(k, out info)) info = cits[k].GetCitizenInfo(k);
                if (info == null) { DropTemp(k); continue; }
                ushort o; if (!cm.CreateCitizenInstance(out o, ref rnd, info, k)) { DropTemp(k); continue; }
                cits[k].m_instance = o; cits[k].CurrentLocation = Citizen.Location.Moving;
                float offs = (n - (picks.Count - 1) / 2f) * 1.6f;
                Vector3 p = vp - face * 2.6f + along * offs;           // 车后 2.6 米，沿车身排开
                p.y = Singleton<TerrainManager>.instance.SampleDetailHeight(p);
                var q = Quaternion.LookRotation(face);
                insts[o].m_frame0.m_position = insts[o].m_frame1.m_position = insts[o].m_frame2.m_position = insts[o].m_frame3.m_position = p;
                insts[o].m_frame0.m_rotation = insts[o].m_frame1.m_rotation = insts[o].m_frame2.m_rotation = insts[o].m_frame3.m_rotation = q;
                insts[o].m_frame0.m_velocity = insts[o].m_frame1.m_velocity = insts[o].m_frame2.m_velocity = insts[o].m_frame3.m_velocity = Vector3.zero;
                insts[o].m_targetPos = new Vector4(p.x, p.y, p.z, 1f);
                insts[o].m_flags = (insts[o].m_flags | CitizenInstance.Flags.CustomColor) & ~(CitizenInstance.Flags.InsideBuilding | CitizenInstance.Flags.Panicking);
                insts[o].m_color = OfficerColor;
                insts[o].m_sourceBuilding = st; insts[o].m_targetBuilding = 0;
                // 0.6.2：不再请求寻路。0.6.1 调 SetTarget 会进入 WaitingPath，寻路成功后原版 HumanAI.Spawn 把人传送到人行道起点，
                // 而且 Spawn 早于写位置，人被登记在地图中心那一格的渲染网格里 → 看不见。现在先写位置，再 Spawn（内部 AddToGrid）。
                try { insts[o].Spawn(o); } catch (Exception e) { Debug.LogWarning("[Zombie] 警员 Spawn 失败: " + e.Message); }
                InstState[o] = 5; InstCitizen[o] = k; ChaseDest[o] = p; Post[o] = p; LastMove[o] = 0;
                offAmmo[o] = (int)Settings.I.PoliceAmmo; offCd[o] = frame + (uint)Settings.I.AimFrames + (uint)(n * 14) + rnd.UInt32((uint)Mathf.Max(1f, Settings.I.ShotJitter + 1f));
                CopOf(k);
                OffMode[o] = 0; OffTgt[o] = 0; OffLastMoveCheck[o] = 0;
                crew.Add(o); OfficersOut++;
                Say(o, n == 0 ? "下车！搜索前进！" : "收到！", 0);
            }
            if (crew.Count == 0) return false;
            carOfficers[v] = crew;
            var vid = InstanceID.Empty; vid.Vehicle = v;
            Log($"{crew.Count} 名警员持枪下车搜索", vp, EvBlue, vid);
            ZTrace.E("deploy", $"\"car\":{v},\"n\":{crew.Count},\"offs\":[{string.Join(",", crew.ConvertAll(x => x.ToString()).ToArray())}]");
            return true;
        }
        static readonly Color32 OfficerColor = new Color32(40, 90, 220, 255);

        // 警员回到车上（或车没了）：收起步行实体，人算回到警局在岗
        static void RecallAll(ushort v)
        {
            List<ushort> crew; if (!carOfficers.TryGetValue(v, out crew)) return;
            carOfficers.Remove(v);
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer; var cits = cm.m_citizens.m_buffer;
            foreach (var o in crew)
            {
                uint k = InstCitizen[o];
                if (InstState[o] == 5 && (insts[o].m_flags & CitizenInstance.Flags.Created) != 0 && insts[o].m_citizen == k)
                {
                    InstState[o] = 0;
                    cm.ReleaseCitizenInstance(o);
                    if (TempCrew.ContainsKey(k)) { Cop tc; lock (Cops) if (Cops.TryGetValue(k, out tc) && tc.Gone == null) tc.Gone = "随车警员，已随车离开"; DropTemp(k); }
                    else if (k != 0 && !cits[k].Dead) cits[k].CurrentLocation = Citizen.Location.Work;
                }
            }
        }

        static void ClearCar(ushort v) { if (!carOfficers.ContainsKey(v)) ResetCar(v); }

        // 随车警员（原版同款现造的警察市民）：收队/造失败时释放，免得留下没家没工作的人
        internal static readonly Dictionary<uint, CitizenInfo> TempCrew = new Dictionary<uint, CitizenInfo>();
        internal static int TempCrewMade;
        static void DropTemp(uint k)
        {
            if (k == 0 || !TempCrew.Remove(k)) return;
            var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
            if (!cits[k].Dead && !Recs.ContainsKey(k)) Singleton<CitizenManager>.instance.ReleaseCitizen(k);
        }


        static bool NearestCar(Vector3 pos, float radius, out Vector3 best)
        {
            best = Vector3.zero; float bd = radius * radius; bool ok = false;
            foreach (var c in EngagedCarPos) { float d2 = (c - pos).sqrMagnitude; if (d2 < bd) { bd = d2; best = c; ok = true; } }
            return ok;
        }

        static void Disengage(ushort v) => ClearCar(v);

        static ushort PoliceStationNear(Vector3 pos, float radius)
        {
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer;
            float cell = BuildingManager.BUILDINGGRID_CELL_SIZE; int res = BuildingManager.BUILDINGGRID_RESOLUTION;
            int x0 = Mathf.Max((int)((pos.x - radius) / cell + res / 2f), 0), x1 = Mathf.Min((int)((pos.x + radius) / cell + res / 2f), res - 1);
            int z0 = Mathf.Max((int)((pos.z - radius) / cell + res / 2f), 0), z1 = Mathf.Min((int)((pos.z + radius) / cell + res / 2f), res - 1);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    ushort b = bm.m_buildingGrid[z * res + x]; int guard = 0;
                    while (b != 0 && guard++ < 49152)
                    {
                        var info = bs[b].Info;
                        if (info != null && info.m_buildingAI is PoliceStationAI && bs[b].m_productionRate > 0
                            && (bs[b].m_flags & Building.Flags.Created) != 0 && (bs[b].m_position - pos).sqrMagnitude < radius * radius) return b;
                        b = bs[b].m_nextGridBuilding;
                    }
                }
            return 0;
        }

        static void TryGrab(ushort prey, ushort zombieInst, uint frame)
        {
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer; var cits = cm.m_citizens.m_buffer;
            uint k = insts[prey].m_citizen;
            if (k == 0 || Immune(k) || grabUntil.ContainsKey(prey)) return;
            uint cd; if (escaped.TryGetValue(k, out cd) && frame < cd) return;
            float pct = Settings.I.GrabPct;
            if ((insts[prey].m_flags & (CitizenInstance.Flags.WaitingTransport | CitizenInstance.Flags.WaitingTaxi | CitizenInstance.Flags.SittingDown)) != 0) pct *= 2f;   // 等车/坐着的人跑不掉
            var age = Citizen.GetAgeGroup(cits[k].Age);
            if (age == Citizen.AgeGroup.Senior || age == Citizen.AgeGroup.Child) pct *= 1.5f;
            if (frame < FallUntil[prey]) pct *= 3f;   // 摔倒的人基本跑不掉
            if (!Roll(Mathf.Min(pct, 100f))) return;
            bool wasOfficer = InstState[prey] == 5;
            GrabWasOfficer[prey] = wasOfficer;
            ZTrace.E("grab", $"\"z\":{zombieInst},\"prey\":{prey},\"officer\":{(wasOfficer ? "true" : "false")},\"pos\":{ZTrace.P(insts[prey].GetLastFramePosition())}");
            fleeUntil.Remove(prey); fleeStart.Remove(prey); Refuge[prey] = 0; FallUntil[prey] = 0; FallAt[prey] = 0;
            InstState[prey] = 2; InstCitizen[prey] = k;
            grabUntil[prey] = frame + 180; grabbedBy[prey] = zombieInst;
            ChaseDest[zombieInst] = insts[prey].GetLastFramePosition();   // 扑到猎物身上
            insts[prey].m_flags |= CitizenInstance.Flags.Panicking;
            Grabs++;
            Log($"{CName(k)} 被丧尸抓住了！", insts[prey].GetLastFramePosition(), EvOrange); Say(prey, InstState[prey] == 2 && wasOfficer ? "我被咬了！！" : "放开我！！", wasOfficer ? (byte)0 : (byte)1); Say(zombieInst, "吼！", 2); Sound(0, insts[prey].GetLastFramePosition());
        }

        static void ResolveGrabs(uint frame)
        {
            if (grabUntil.Count == 0) return;
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer;
            clearInst.Clear();
            foreach (var kv in grabUntil) if (frame >= kv.Value) clearInst.Add(kv.Key);
            foreach (var prey in clearInst)
            {
                grabUntil.Remove(prey); grabbedBy.Remove(prey);
                InstState[prey] = 0;
                uint k = InstCitizen[prey];
                if ((insts[prey].m_flags & CitizenInstance.Flags.Created) == 0 || insts[prey].m_citizen != k || k == 0) continue;
                Vector3 pos = insts[prey].GetLastFramePosition();
                int roll = rnd.Int32(100u);
                if (roll < Settings.I.GrabKillPct) { Log($"{CName(k)} 被丧尸咬死", pos, EvRed); Sound(3, pos); KillOnStreet(k, prey, pos, frame); Rec wd; if (Recs.TryGetValue(k, out wd) && wd.Stage == Infected) Recs.Remove(k); GrabKills++; Bitten++; }
                else if (roll < Settings.I.GrabKillPct + Settings.I.GrabTurnPct) { Log($"{CName(k)} 被咬后当场变成丧尸", pos, EvRed); MakeZombie(k, frame); GrabTurns++; lock (DeathMarks) DeathMarks.Add(new Vector4(pos.x, pos.y, pos.z, frame)); }
                else { if (GrabWasOfficer[prey]) ZTrace.E("officer_wounded", $"\"off\":{prey}"); Log($"{CName(k)} 被抓伤后挣脱逃走，急需送医", pos, EvOrange); Wound(k, frame); escaped[k] = frame + (uint)Mathf.Max(0f, Settings.I.WoundRegrabFrames); GrabEscapes++; }
            }
        }

        // 街上当场死亡：去掉街上的实体，人算死在家里（原版灵车去家里收）；没家的游客直接移除
        static readonly Color32 CorpseColor = new Color32(120, 20, 20, 255);
        // 丧尸被打死：它正在咬的人当场获救（不再等咬完）
        static void ReleaseGrabsBy(ushort z, Vector3 zpos, uint frame)
        {
            if (grabbedBy.Count == 0) return;
            var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
            foreach (var kv in new List<KeyValuePair<ushort, ushort>>(grabbedBy))
            {
                if (kv.Value != z) continue;
                ushort prey = kv.Key; grabbedBy.Remove(prey); grabUntil.Remove(prey);
                uint pk = InstCitizen[prey];
                insts[prey].m_flags &= ~(CitizenInstance.Flags.SittingDown);
                if ((insts[prey].m_flags & CitizenInstance.Flags.Created) == 0 || insts[prey].m_citizen != pk) { InstState[prey] = 0; continue; }
                Rescued++;
                if (curShooter != 0) CopOf(curShooter).Saves++;
                Log($"丧尸被击毙，{CName(pk)} 得救了", zpos, EvGreen);
                ZTrace.E("rescue", $"\"z\":{z},\"prey\":{prey},\"officer\":{(GrabWasOfficer[prey] ? "true" : "false")}");
                if (GrabWasOfficer[prey]) { InstState[prey] = 5; Say(prey, "谢了兄弟！", 0); }
                else { InstState[prey] = 0; Say(prey, "谢谢！！", 1); StartFlee(prey, pk, zpos, frame); }
            }
        }

        internal static void KillOnStreet(uint k, ushort inst, Vector3 pos, uint frame)
        {
            if (inst != 0 && InstState[inst] == 1) ReleaseGrabsBy(inst, pos, frame);
            lock (DeathMarks) DeathMarks.Add(new Vector4(pos.x, pos.y, pos.z, frame));
            fleeUntil.Remove(inst); fleeStart.Remove(inst);
            if (Settings.I.CorpseSeconds > 0 && inst != 0)
            {
                // 尸体：原地倒下（借坐下动作）、暗红色，停留一会儿再真正移除
                var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
                InstState[inst] = 4; InstCitizen[inst] = k;
                // 平躺：原版没有躺下的动作，渲染用的是实体朝向（RenderInstance → Matrix4x4.SetTRS，已核），绕横轴转 90°
                Vector3 fw = insts[inst].GetLastFrameData().m_rotation * Vector3.forward; fw.y = 0; if (fw.sqrMagnitude < 0.01f) fw = Vector3.forward;
                LieRot[inst] = Quaternion.LookRotation(fw.normalized) * Quaternion.Euler(-90f, 0f, 0f);
                ZTrace.E("corpse", $"\"inst\":{inst},\"cit\":{k},\"pos\":{ZTrace.P(pos)},\"was_zombie\":{(Recs.ContainsKey(k) && Recs[k].Stage == Zombie ? "true" : "false")}");
                insts[inst].m_flags = (insts[inst].m_flags | CitizenInstance.Flags.CustomColor) & ~(CitizenInstance.Flags.Panicking | CitizenInstance.Flags.SittingDown);
                insts[inst].m_color = CorpseColor;
                corpseUntil[inst] = frame + (uint)(Settings.I.CorpseSeconds * 60f);
                Corpses++;
                return;
            }
            FinishDeath(k, inst);
        }

        static void FinishDeath(uint k, ushort inst)
        {
            var cm = Singleton<CitizenManager>.instance; var cits = cm.m_citizens.m_buffer;
            InstState[inst] = 0;
            ushort home = cits[k].m_homeBuilding;
            Vector3 cpos = Singleton<CitizenManager>.instance.m_instances.m_buffer[inst].GetLastFramePosition();
            cm.ReleaseCitizenInstance(inst);
            if (Settings.I.CorpseToBuilding)
            {
                // 按普通死者处理：记成死在旁边那栋楼里 → 原版派灵车来这栋楼收
                ushort nb = NearestBuilding(cpos, 80f);
                var bsb = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
                if (nb != 0 && (bsb[nb].m_flags & (Building.Flags.Abandoned | Building.Flags.Collapsed)) == 0)
                {
                    cits[k].SetVisitplace(k, nb, 0u);
                    if (cits[k].m_visitBuilding == nb)
                    {
                        cits[k].CurrentLocation = Citizen.Location.Visit; cits[k].Sick = false; cits[k].Dead = true;
                        var bid = InstanceID.Empty; bid.Building = nb;
                        Log($"尸体已移到「{BName(nb)}」，等灵车来收", bsb[nb].m_position, EvGray, bid);
                        ZTrace.E("corpse_to_building", $"\"cit\":{k},\"bld\":{nb}");
                        return;
                    }
                }
            }
            if (home != 0)
            {
                cits[k].SetVisitplace(k, 0, 0u);
                cits[k].CurrentLocation = Citizen.Location.Home;
                cits[k].Sick = false; cits[k].Dead = true;
            }
            else cm.ReleaseCitizen(k);
        }

        // 0.7.16：半径内最近的警察局（不管大小、类型，包括总局和监狱；废弃/倒塌的不算）
        static ushort NearestPoliceStation(Vector3 pos, float radius)
        {
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer;
            float cell = BuildingManager.BUILDINGGRID_CELL_SIZE; int res = BuildingManager.BUILDINGGRID_RESOLUTION;
            int x0 = Mathf.Max((int)((pos.x - radius) / cell + res / 2f), 0), x1 = Mathf.Min((int)((pos.x + radius) / cell + res / 2f), res - 1);
            int z0 = Mathf.Max((int)((pos.z - radius) / cell + res / 2f), 0), z1 = Mathf.Min((int)((pos.z + radius) / cell + res / 2f), res - 1);
            ushort best = 0; float bd = radius * radius;
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    ushort b = bm.m_buildingGrid[z * res + x]; int guard = 0;
                    while (b != 0 && guard++ < 49152)
                    {
                        var info = bs[b].Info;
                        if (info != null && info.m_buildingAI is PoliceStationAI
                            && (bs[b].m_flags & (Building.Flags.Created | Building.Flags.Abandoned | Building.Flags.Collapsed)) == Building.Flags.Created)
                        { float d2 = (bs[b].m_position - pos).sqrMagnitude; if (d2 < bd) { bd = d2; best = b; } }
                        b = bs[b].m_nextGridBuilding;
                    }
                }
            return best;
        }

        // 半径内最近的「有人往里躲」的警察局；楼没了（拆/塌）就从名单里去掉
        static ushort NearestLure(Vector3 pos, float radius)
        {
            var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer; ushort best = 0; float bd = radius * radius; tmpLure.Clear();
            foreach (var b in LureStations)
            {
                if ((bs[b].m_flags & (Building.Flags.Created | Building.Flags.Collapsed)) != Building.Flags.Created || !IsPolice(b)) { tmpLure.Add(b); continue; }
                float d2 = (bs[b].m_position - pos).sqrMagnitude; if (d2 < bd) { bd = d2; best = b; }
            }
            foreach (var b in tmpLure) LureStations.Remove(b);
            return best;
        }

        // 到警察局门口了吗：楼的半边长 + 10 米
        static bool AtRefuge(ushort i)
        {
            ushort b = Refuge[i]; if (b == 0) return false;
            var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer; var info = bs[b].Info;
            float r = (info != null ? Mathf.Max(info.m_cellWidth, info.m_cellLength) * 4f : 16f) + 10f;
            Vector3 d = Singleton<CitizenManager>.instance.m_instances.m_buffer[i].GetLastFramePosition() - bs[b].m_position; d.y = 0;
            return d.sqrMagnitude < r * r;
        }

        // 走进警局 30 秒后核对：真在楼里 = 进门成功（破门时 InvadeBuilding 会咬到他们）；没在 = 原版没收（多半访客位满了）
        static void RefugeAudit(uint frame)
        {
            if (refugeCheck.Count == 0) return;
            var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer; tmpRef.Clear();
            foreach (var kv in refugeCheck) if (frame >= kv.Value.Value) tmpRef.Add(kv.Key);
            foreach (var k in tmpRef)
            {
                ushort b = refugeCheck[k].Key; refugeCheck.Remove(k);
                ushort at = cits[k].GetBuildingByLocation();
                bool inside = at == b && cits[k].CurrentLocation != Citizen.Location.Moving;
                if (inside) RefugeIn++; else RefugeMiss++;
                ZTrace.E("refuge_check", $"\"cit\":{k},\"station\":{b},\"inside\":{(inside ? "true" : "false")},\"loc\":\"{cits[k].CurrentLocation}\",\"at\":{at}");
            }
        }

        static void StartFlee(ushort i, uint k, Vector3 zombiePos, uint frame)
        {
            var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
            if ((insts[i].m_flags & (CitizenInstance.Flags.Underground | CitizenInstance.Flags.Transition)) != 0) return;
            if (InstState[i] == 0)
            {
                if (fleeUntil.Count >= (int)Settings.I.FleeMax) return;
                var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
                var age = Citizen.GetAgeGroup(cits[k].Age);
                uint stamina = age == Citizen.AgeGroup.Senior || age == Citizen.AgeGroup.Child ? 220u : age == Citizen.AgeGroup.Teen ? 500u : 600u;
                float ws = insts[i].Info != null ? insts[i].Info.m_walkSpeed : 0.7f;
                InstState[i] = 3; InstCitizen[i] = k; FleeSpeed[i] = ws * 1.5f;
                fleeStart[i] = frame; fleeUntil[i] = frame + stamina;
                // 0.6.5 按现实：慌乱奔跑摔跤是小概率事件，每次逃跑只掷一次（0.6.3 每秒判 4%，十秒逃跑约三成会摔，太夸张）
                float fp = Settings.I.FallPct * (age == Citizen.AgeGroup.Senior ? 3f : age == Citizen.AgeGroup.Child ? 2f : 1f);
                FallAt[i] = Roll(fp) ? frame + 30 + rnd.UInt32(Math.Max(stamina - 30, 1u)) : 0u;
                insts[i].m_flags |= CitizenInstance.Flags.Panicking;
                Fled++;
                if (Fled % 5 == 1) Say(i, Pick(CivFlee), 1);
                // 0.7.16：惊呼改成每人按几率掷一次，用真人录音（0.5.x 合成音连成「嘟哩哩哩」，已不用）
                if (Roll(Settings.I.FleeShoutPct)) Sound(5, insts[i].GetLastFramePosition());
                Refuge[i] = Settings.I.RefugeRadius > 0 ? NearestPoliceStation(insts[i].GetLastFramePosition(), Settings.I.RefugeRadius) : (ushort)0;
                if (Refuge[i] != 0) { RefugeRuns++; LureStations.Add(Refuge[i]); }
            }
            // 逃跑方向：背对最近看到的丧尸（ChaseDest 对逃跑者存"威胁点"）
            ChaseDest[i] = zombiePos;
        }

        static void Falling(uint frame)
        {
            if (fleeUntil.Count == 0) return;
            var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
            foreach (var kv in new List<KeyValuePair<ushort, uint>>(fleeUntil))
            {
                ushort i = kv.Key; if (InstState[i] != 3) continue;
                if (FallAt[i] != 0 && frame >= FallAt[i])
                {
                    FallAt[i] = 0; FallUntil[i] = frame + (uint)Settings.I.FallFrames; Falls++;
                    insts[i].m_flags |= CitizenInstance.Flags.SittingDown;
                    fleeUntil[i] = Math.Max(kv.Value, FallUntil[i] + 60);   // 爬起来后接着跑
                    Say(i, "啊！摔倒了……", 1);
                }
                else if (FallUntil[i] != 0 && frame >= FallUntil[i]) { FallUntil[i] = 0; insts[i].m_flags &= ~CitizenInstance.Flags.SittingDown; }
            }
        }

        static void EndStates(uint frame)
        {
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer;
            clearInst.Clear();
            RefugeAudit(frame);
            foreach (var kv in fleeUntil) if (frame >= kv.Value || AtRefuge(kv.Key)) clearInst.Add(kv.Key);
            foreach (var i in clearInst)
            {
                fleeUntil.Remove(i); fleeStart.Remove(i); ushort rf = Refuge[i]; Refuge[i] = 0;
                if (InstState[i] != 3) continue;
                InstState[i] = 0;
                if ((insts[i].m_flags & CitizenInstance.Flags.Created) == 0 || insts[i].m_citizen != InstCitizen[i]) continue;
                insts[i].m_flags &= ~CitizenInstance.Flags.Panicking;
                var info = insts[i].Info;
                // 0.7.12（用户 2026-12-20「警察局平时没人值班」）：去上班路上的人逃完接着去上班，不就近躲进别的楼
                // （原来每次都躲进别人家，下一次 1.5 游戏小时后才再出门，丧尸多的片区员工永远到不了岗）。抓伤的人照旧躲楼等救护车。
                uint kc = insts[i].m_citizen; var cz = cm.m_citizens.m_buffer;
                ushort work = kc != 0 ? cz[kc].m_workBuilding : (ushort)0;
                Rec wr; bool wounded = Recs.TryGetValue(kc, out wr) && wr.Wounded;
                // 0.7.16：跑到警察局门口 → 交给原版走进去（警局的访客位 = 牢房容量，满了进不去；30 秒后核对，见 RefugeAudit）
                if (rf != 0 && info != null && info.m_citizenAI != null && kc != 0
                    && (Singleton<BuildingManager>.instance.m_buildings.m_buffer[rf].m_flags & (Building.Flags.Created | Building.Flags.Abandoned | Building.Flags.Collapsed)) == Building.Flags.Created)
                {
                    try { info.m_citizenAI.SetTarget(i, ref insts[i], rf); refugeCheck[kc] = new KeyValuePair<ushort, uint>(rf, frame + 1800); } catch { }
                    continue;
                }
                if (Settings.I.ResumeCommute && work != 0 && insts[i].m_targetBuilding == work && !wounded && info != null && info.m_citizenAI != null)
                {
                    try { info.m_citizenAI.SetTarget(i, ref insts[i], work); ResumedCommute++; } catch { }
                    continue;
                }
                // 跑累了：就近找楼躲进去（原版重新寻路），不回原路线
                ushort hide = NearestBuilding(insts[i].GetLastFramePosition(), 60f);
                if (hide != 0 && info != null && info.m_citizenAI != null)
                {
                    try { info.m_citizenAI.SetTarget(i, ref insts[i], hide); } catch { }
                }
            }
            clearInst.Clear();
            foreach (var kv in corpseUntil) if (frame >= kv.Value) clearInst.Add(kv.Key);
            foreach (var i in clearInst)
            {
                corpseUntil.Remove(i);
                uint k = InstCitizen[i];
                if (InstState[i] != 4) continue;
                if ((insts[i].m_flags & CitizenInstance.Flags.Created) == 0 || insts[i].m_citizen != k) { InstState[i] = 0; continue; }
                FinishDeath(k, i);
            }
        }

        // 逃跑者的速度随体力下降：开始 1.5 倍，结束时降到 0.8 倍
        // 直线走向 ChaseDest，遇楼/水绕行；返回 false = 这一步交还原版
        internal static bool MoveWalker(ushort id, ref CitizenInstance.Frame f, float speed, uint dt)
        {
            var tm = Singleton<TerrainManager>.instance;
            Vector3 pos = f.m_position, to = ChaseDest[id] - pos; to.y = 0;
            if (pos.y - tm.SampleDetailHeight(pos) > 2f) return false;
            float step = speed * MetersPerFramePerSpeed * dt;
            Vector3 vel = Vector3.zero;
            if (to.sqrMagnitude > 0.25f)
            {
                Vector3 dir = to.normalized; float len = Mathf.Min(step, to.magnitude); bool found = false;
                foreach (float ang in Patches.Detour)
                {
                    Vector3 d = Quaternion.Euler(0, ang, 0) * dir;
                    if (Patches.Walkable(pos + d * Mathf.Max(len, 1.5f))) { vel = d * len; found = true; break; }
                }
                if (!found) return false;
            }
            pos += vel;
            pos.y = Mathf.Lerp(pos.y, tm.SampleDetailHeight(pos), 0.5f);
            f.m_position = pos; f.m_velocity = dt > 0 ? vel / dt : Vector3.zero;
            if (vel.sqrMagnitude > 1e-6f) f.m_rotation = Quaternion.LookRotation(new Vector3(vel.x, 0, vel.z));
            f.m_insideBuilding = false;
            return true;
        }

        internal static float FleeFactor(ushort i, uint now)
        {
            uint a, b;
            if (!fleeStart.TryGetValue(i, out a) || !fleeUntil.TryGetValue(i, out b) || b <= a) return 0.8f;
            return Mathf.Lerp(1f, 0.53f, Mathf.Clamp01((now - a) / (float)(b - a)));
        }

        static void Calibrate(uint frame)
        {
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer; var cits = cm.m_citizens.m_buffer;
            if (calib.Count < 12)
            {
                ushort i = (ushort)(rnd.UInt32(65534u) + 1);
                if ((insts[i].m_flags & (CitizenInstance.Flags.Created | CitizenInstance.Flags.OnPath)) == (CitizenInstance.Flags.Created | CitizenInstance.Flags.OnPath)
                    && (insts[i].m_flags & (CitizenInstance.Flags.InsideBuilding | CitizenInstance.Flags.Underground | CitizenInstance.Flags.Panicking | CitizenInstance.Flags.WaitingTransport)) == 0
                    && InstState[i] == 0 && insts[i].m_citizen != 0 && cits[insts[i].m_citizen].m_vehicle == 0 && !calib.ContainsKey(i))
                { var p = insts[i].GetLastFramePosition(); calib[i] = new Vector4(p.x, p.y, p.z, frame); }
            }
            clearInst.Clear();
            foreach (var kv in calib)
            {
                if (frame < (uint)kv.Value.w + 128) continue;
                clearInst.Add(kv.Key);
                ushort i = kv.Key;
                if ((insts[i].m_flags & CitizenInstance.Flags.Created) == 0 || insts[i].Info == null) continue;
                float d = (insts[i].GetLastFramePosition() - new Vector3(kv.Value.x, kv.Value.y, kv.Value.z)).magnitude;
                float ws = insts[i].Info.m_walkSpeed; if (ws <= 0.05f) continue;
                float v = d / (frame - (uint)kv.Value.w) / ws;
                if (v < 0.005f || v > 1f) continue;   // 停着等灯 / 被传送的样本丢掉
                MetersPerFramePerSpeed = Calibrated ? Mathf.Lerp(MetersPerFramePerSpeed, v, 0.2f) : v; Calibrated = true;
            }
            foreach (var i in clearInst) calib.Remove(i);
        }

        static ushort NearestBuilding(Vector3 pos, float radius)
        {
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer;
            float cell = BuildingManager.BUILDINGGRID_CELL_SIZE; int res = BuildingManager.BUILDINGGRID_RESOLUTION;
            int cx = Mathf.Clamp((int)(pos.x / cell + res / 2f), 0, res - 1), cz = Mathf.Clamp((int)(pos.z / cell + res / 2f), 0, res - 1);
            ushort best = 0; float bd = radius * radius;
            for (int z = Mathf.Max(cz - 1, 0); z <= Mathf.Min(cz + 1, res - 1); z++)
                for (int x = Mathf.Max(cx - 1, 0); x <= Mathf.Min(cx + 1, res - 1); x++)
                {
                    ushort b = bm.m_buildingGrid[z * res + x]; int guard = 0;
                    while (b != 0 && guard++ < 49152)
                    {
                        if ((bs[b].m_flags & Building.Flags.Created) != 0)
                        {
                            var info = bs[b].Info;
                            float reach = info != null ? Mathf.Max(info.m_cellWidth, info.m_cellLength) * 4f + radius : radius;
                            float d2 = (bs[b].m_position - pos).sqrMagnitude;
                            if (d2 < reach * reach && d2 < bd + reach * reach) { if (best == 0 || d2 < bd) { bd = d2; best = b; } }
                        }
                        b = bs[b].m_nextGridBuilding;
                    }
                }
            return best;
        }

        static void Kill(uint id)
        {
            var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
            cits[id].Sick = false;
            cits[id].Dead = true;   // 在楼里死亡 → 原版 CommonBuildingAI 会叫灵车
            Cop cp; lock (Cops) if (Cops.TryGetValue(id, out cp)) cp.BittenInside = true;
        }

        // 0.7.10 警员去向：市民记录还在就记最后状态；记录没了（或编号被新市民复用：年龄变小）就按最后状态写原因
        static void CopWatch()
        {
            var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer; var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
            lock (Cops) foreach (var c in Cops.Values)
            {
                if (c.Gone != null) continue;
                uint k = c.Cit; if (k == 0 || k >= cits.Length) continue;
                bool alive = (cits[k].m_flags & Citizen.Flags.Created) != 0;
                if (alive && c.LastAge >= 0 && cits[k].Age + 2 < c.LastAge) alive = false;   // 编号被复用
                if (!alive)
                {
                    c.Gone = c.Dead ? "殉职，遗体已被灵车收走"
                        : c.LastZombie ? "变成丧尸后死亡，遗体已收走"
                        : c.BittenInside ? "在楼里被丧尸咬死，遗体已收走"
                        : c.LastDead ? "已去世（老死或病死），遗体已收走"
                        : c.LastHomeBad ? "家没了（楼废弃、倒塌或被拆），搬离城市"
                        : c.LastAge < 0 ? "读档前就不在了，原因不明"
                        : "搬离城市（原因不明）";
                    Debug.Log($"[Zombie] 警员档案：{c.Name} 不在城市了 → {c.Gone}（击毙 {c.Kills}）");
                    ZTrace.E("cop_gone", $"\"cit\":{k},\"why\":\"{c.Gone}\"");
                    continue;
                }
                c.LastAge = cits[k].Age; c.LastDead = cits[k].Dead; c.LastZombie = Recs.ContainsKey(k);
                ushort hb = cits[k].m_homeBuilding;
                c.LastHomeBad = hb == 0 || (bs[hb].m_flags & (Building.Flags.Created | Building.Flags.Deleted)) != Building.Flags.Created
                    || (bs[hb].m_flags & (Building.Flags.Abandoned | Building.Flags.Collapsed)) != 0;
            }
        }

        static ushort StreetContact(uint self, Vector3 pos, uint frame)
        {
            var cm = Singleton<CitizenManager>.instance;
            var insts = cm.m_instances.m_buffer; var cits = cm.m_citizens.m_buffer;
            float cell = CitizenManager.CITIZENGRID_CELL_SIZE; int res = CitizenManager.CITIZENGRID_RESOLUTION;
            const float bite = 8f, panic = 25f;
            float hunt = Settings.I.HuntRadius, rr = Mathf.Max(hunt, panic);
            ushort prey = 0; float best = hunt * hunt;
            int x0 = Mathf.Max((int)((pos.x - rr) / cell + res / 2f), 0), x1 = Mathf.Min((int)((pos.x + rr) / cell + res / 2f), res - 1);
            int z0 = Mathf.Max((int)((pos.z - rr) / cell + res / 2f), 0), z1 = Mathf.Min((int)((pos.z + rr) / cell + res / 2f), res - 1);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    ushort i = cm.m_citizenGrid[z * res + x]; int guard = 0;
                    while (i != 0 && guard++ < 65536)
                    {
                        uint k = insts[i].m_citizen;
                        if (k != 0 && k != self && cits[k].m_vehicle == 0 && !Immune(k) && InstState[i] != 4 && !cits[k].Dead
                            && (insts[i].m_flags & CitizenInstance.Flags.InsideBuilding) == 0)
                        {
                            float d2 = (insts[i].GetLastFramePosition() - pos).sqrMagnitude;
                            if (d2 < best) { best = d2; prey = i; }
                            // 0.3.3：碰到不算攻击，只有 TryGrab 抓住才结算（用户要求）
                            if (InstState[i] == 5) { }   // 警员不逃
                            else if (Settings.I.Flee && d2 < panic * panic && (InstState[i] == 0 || InstState[i] == 3))
                                StartFlee(i, k, pos, frame);
                            else if (Settings.I.Panic && d2 < panic * panic && !panicUntil.ContainsKey(i))
                            {
                                insts[i].m_flags |= CitizenInstance.Flags.Panicking;
                                panicUntil[i] = frame + 300;
                            }
                        }
                        i = insts[i].m_nextGridInstance;
                    }
                }
            return prey;
        }

        static void InvadeBuilding(ushort b, uint self, uint frame)
        {
            var cm = Singleton<CitizenManager>.instance; var units = cm.m_units.m_buffer; var cits = cm.m_citizens.m_buffer;
            uint u = Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].m_citizenUnits; int guard = 0;
            while (u != 0 && guard++ < 524288)
            {
                TryInvade(units[u].m_citizen0, b, self, frame, cits); TryInvade(units[u].m_citizen1, b, self, frame, cits);
                TryInvade(units[u].m_citizen2, b, self, frame, cits); TryInvade(units[u].m_citizen3, b, self, frame, cits);
                TryInvade(units[u].m_citizen4, b, self, frame, cits);
                u = units[u].m_nextUnit;
            }
        }

        static void TryInvade(uint c, ushort b, uint self, uint frame, Citizen[] cits)
        {
            if (c == 0 || c == self || cits[c].Dead || Immune(c)) return;
            if (cits[c].GetBuildingByLocation() != b || cits[c].CurrentLocation == Citizen.Location.Moving) return;
            if (!Roll(Settings.I.InvadePct)) return;
            if (Roll(Settings.I.KillPct)) { cits[c].Sick = false; cits[c].Dead = true; Bitten++; }   // 楼里死亡 → 原版叫灵车
            else Infect(c, frame);
        }

        // 0.7.16：丧尸不碰的人 = 已经在册的感染者/丧尸；但「抓伤」的人过了冷却（escaped）还会被再抓（用户 2026-12-22）
        static bool Immune(uint k)
        {
            Rec r; if (!Recs.TryGetValue(k, out r)) return false;
            return !(r.Wounded && r.Stage == Infected);
        }

        static bool IsPolice(ushort b)
        {
            var info = Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].Info;
            return info != null && info.m_buildingAI is PoliceStationAI;
        }

        static bool IsHospital(ushort b)
        {
            var info = Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].Info;
            return info != null && (info.m_buildingAI is HospitalAI || info.m_buildingAI is MedicalCenterAI);
        }

        static int CountPresent(ushort b, int stopAt)
        {
            var cm = Singleton<CitizenManager>.instance; var units = cm.m_units.m_buffer; var cits = cm.m_citizens.m_buffer;
            uint u = Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].m_citizenUnits; int n = 0, guard = 0;
            while (u != 0 && guard++ < 524288 && n < stopAt)
            {
                n += P(units[u].m_citizen0, b, cits) + P(units[u].m_citizen1, b, cits) + P(units[u].m_citizen2, b, cits)
                   + P(units[u].m_citizen3, b, cits) + P(units[u].m_citizen4, b, cits);
                u = units[u].m_nextUnit;
            }
            return n;
        }
        static int P(uint c, ushort b, Citizen[] cits)
            => c != 0 && !cits[c].Dead && !Immune(c) && cits[c].CurrentLocation != Citizen.Location.Moving && cits[c].GetBuildingByLocation() == b ? 1 : 0;

        // 在 pos 周围 radius 内随机挑一栋里面有活人的楼（排除 except）
        static ushort FindBuildingWithPeople(Vector3 pos, float radius, ushort except)
        {
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer;
            float cell = BuildingManager.BUILDINGGRID_CELL_SIZE; int res = BuildingManager.BUILDINGGRID_RESOLUTION;
            int x0 = Mathf.Max((int)((pos.x - radius) / cell + res / 2f), 0), x1 = Mathf.Min((int)((pos.x + radius) / cell + res / 2f), res - 1);
            int z0 = Mathf.Max((int)((pos.z - radius) / cell + res / 2f), 0), z1 = Mathf.Min((int)((pos.z + radius) / cell + res / 2f), res - 1);
            ushort pick = 0; int seen = 0; float nearest = 0f;
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    ushort b = bm.m_buildingGrid[z * res + x]; int guard = 0;
                    while (b != 0 && guard++ < 49152)
                    {
                        if (b != except && (bs[b].m_flags & (Building.Flags.Created | Building.Flags.Abandoned | Building.Flags.Collapsed)) == Building.Flags.Created
                            && (bs[b].m_position - pos).sqrMagnitude < radius * radius && CountPresent(b, 1) > 0)
                        {
                            float d2 = (bs[b].m_position - pos).sqrMagnitude;
                            if (seen == 0 || d2 < nearest) { nearest = d2; pick = b; }
                            seen++;
                        }
                        b = bs[b].m_nextGridBuilding;
                    }
                }
            return pick;
        }

        static bool PoliceNear(Vector3 pos)
        {
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer;
            float radius = Settings.I.PoliceRadius, cell = BuildingManager.BUILDINGGRID_CELL_SIZE; int res = BuildingManager.BUILDINGGRID_RESOLUTION;
            int x0 = Mathf.Max((int)((pos.x - radius) / cell + res / 2f), 0), x1 = Mathf.Min((int)((pos.x + radius) / cell + res / 2f), res - 1);
            int z0 = Mathf.Max((int)((pos.z - radius) / cell + res / 2f), 0), z1 = Mathf.Min((int)((pos.z + radius) / cell + res / 2f), res - 1);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    ushort b = bm.m_buildingGrid[z * res + x]; int guard = 0;
                    while (b != 0 && guard++ < 49152)
                    {
                        var info = bs[b].Info;
                        if (info != null && info.m_buildingAI is PoliceStationAI && bs[b].m_productionRate > 0
                            && (bs[b].m_flags & Building.Flags.Created) != 0 && (bs[b].m_position - pos).sqrMagnitude < radius * radius) return true;
                        b = bs[b].m_nextGridBuilding;
                    }
                }
            return false;
        }

        static Vector3 RandomBuildingPos()
        {
            var bs = Singleton<BuildingManager>.instance.m_buildings;
            for (int t = 0; t < 64; t++)
            {
                uint b = rnd.UInt32(bs.m_size);
                if (b != 0 && (bs.m_buffer[b].m_flags & Building.Flags.Created) != 0 && CountPresent((ushort)b, 1) > 0) return bs.m_buffer[b].m_position;
            }
            return Vector3.zero;
        }

        // 在 pos 附近爆发：先抓街上的人，不够再从附近楼里抓
        internal static int SpawnNear(Vector3 pos, int count, uint frame)
        {
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer; var cits = cm.m_citizens.m_buffer;
            float cell = CitizenManager.CITIZENGRID_CELL_SIZE; int res = CitizenManager.CITIZENGRID_RESOLUTION; float rr = 250f;
            int made = 0;
            int x0 = Mathf.Max((int)((pos.x - rr) / cell + res / 2f), 0), x1 = Mathf.Min((int)((pos.x + rr) / cell + res / 2f), res - 1);
            int z0 = Mathf.Max((int)((pos.z - rr) / cell + res / 2f), 0), z1 = Mathf.Min((int)((pos.z + rr) / cell + res / 2f), res - 1);
            for (int z = z0; z <= z1 && made < count; z++)
                for (int x = x0; x <= x1 && made < count; x++)
                {
                    ushort i = cm.m_citizenGrid[z * res + x]; int guard = 0;
                    while (i != 0 && guard++ < 65536 && made < count)
                    {
                        uint k = insts[i].m_citizen;
                        if (k != 0 && cits[k].m_vehicle == 0 && !cits[k].Dead && !Recs.ContainsKey(k)) { MakeZombie(k, frame); made++; }
                        i = insts[i].m_nextGridInstance;
                    }
                }
            for (int t = 0; t < 8 && made < count; t++)
            {
                ushort b = FindBuildingWithPeople(pos, rr, 0);
                if (b == 0) break;
                var units = cm.m_units.m_buffer;
                uint u = Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].m_citizenUnits; int guard = 0;
                while (u != 0 && guard++ < 524288 && made < count)
                {
                    foreach (var c in new[] { units[u].m_citizen0, units[u].m_citizen1, units[u].m_citizen2, units[u].m_citizen3, units[u].m_citizen4 })
                        if (made < count && P(c, b, cits) == 1) { MakeZombie(c, frame); made++; }
                    u = units[u].m_nextUnit;
                }
            }
            Debug.Log($"[Zombie] 爆发：零号病人 {made} 个 @ {pos}");
            if (made > 0) Log($"丧尸爆发！出现 {made} 个零号病人", pos, EvRed);
            ZTrace.E("outbreak", $"\"n\":{made},\"pos\":{ZTrace.P(pos)}");
            return made;
        }

        internal static void CureAll()
        {
            var cm = Singleton<CitizenManager>.instance; var cits = cm.m_citizens.m_buffer; var insts = cm.m_instances.m_buffer;
            int n;
            lock (Lock)
            {
                n = Recs.Count;
                foreach (var id in Recs.Keys)
                {
                    cits[id].Sick = false;
                    ushort i = cits[id].m_instance;
                    if (i != 0) insts[i].m_flags &= ~CitizenInstance.Flags.CustomColor;
                }
                Recs.Clear(); ZombieInstances = new ushort[0]; WoundedInstances = new ushort[0]; SiegedBuildings = new ushort[0]; ZombieBuildings = new ushort[0];
                // 0.6.4：只复位丧尸(1)/被抓(2)/逃跑(3)；警员(5)和尸体(4)交给原来的收尾流程，免得警员变成没人管的实体
                for (int i = 1; i < InstState.Length; i++)
                {
                    byte st = InstState[i];
                    if (st == 1 || st == 2 || st == 3) { InstState[i] = 0; if (st != 1) insts[i].m_flags &= ~(CitizenInstance.Flags.Panicking | CitizenInstance.Flags.SittingDown); }
                }
                grabUntil.Clear(); grabbedBy.Clear(); prevInst.Clear(); fleeUntil.Clear(); fleeStart.Clear(); Array.Clear(FallUntil, 0, FallUntil.Length); Array.Clear(FallAt, 0, FallAt.Length);
                ReportedUntil.Clear(); ReportedBuildings = new ushort[0];
            }
            Log($"已全部治愈（{n} 人）", Vector3.zero, EvGreen);
            Debug.Log("[Zombie] 已治愈全部 " + n);
        }

        internal static void Clear()
        {
            lock (Lock) { Array.Clear(InstState, 0, InstState.Length); grabUntil.Clear(); grabbedBy.Clear(); prevInst.Clear(); escaped.Clear(); ammo.Clear(); shotCd.Clear(); reportCd.Clear(); Array.Clear(FallUntil, 0, FallUntil.Length); Array.Clear(Engaged, 0, Engaged.Length); engTarget.Clear(); engStart.Clear(); carOfficers.Clear(); carFace.Clear(); leftUntil.Clear(); leftAt.Clear(); noCrewUntil.Clear(); refugeCheck.Clear(); LureStations.Clear(); TempCrew.Clear(); Array.Clear(Refuge, 0, Refuge.Length); lastSeen.Clear(); lastSeenAt.Clear(); snapAt.Clear(); copBiteCd.Clear(); CopDownUntil.Clear(); EngagedCarPos = new Vector3[0]; fleeUntil.Clear(); fleeStart.Clear(); corpseUntil.Clear(); ReportedUntil.Clear(); ReportedBuildings = new ushort[0]; lock (Bubbles) Bubbles.Clear(); lock (Events) Events.Clear(); lock (ShotList) ShotList.Clear(); invadeCd.Clear(); DeathMarks.Clear(); Recs.Clear(); panicUntil.Clear(); ZombieInstances = new ushort[0]; TotalInfected = Cured = Killed = Decayed = Turned = Bitten = Wounded = Treated = 0; RedAlert = false; lock (Cops) Cops.Clear(); }
        }

        // 存档：版本 1
        internal static byte[] Serialize()
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            lock (Lock)
            {
                w.Write((byte)3); w.Write(RedAlert);
                w.Write(TotalInfected); w.Write(Cured); w.Write(Killed); w.Write(Decayed); w.Write(Turned);
                w.Write(Recs.Count);
                foreach (var kv in Recs) { w.Write(kv.Key); w.Write(kv.Value.Stage); w.Write(kv.Value.Until); w.Write(kv.Value.Wounded); }
                lock (Cops)
                {
                    w.Write(Cops.Count);
                    foreach (var c in Cops.Values) { w.Write(c.Cit); w.Write(c.Name ?? ""); w.Write(c.Kills); w.Write(c.Shots); w.Write(c.Hits); w.Write(c.Saves); w.Write(c.Dead); }
                }
            }
            w.Flush(); return ms.ToArray();
        }

        internal static void Deserialize(byte[] data)
        {
            Clear();
            if (data == null || data.Length == 0) return;
            var r = new BinaryReader(new MemoryStream(data));
            byte ver = r.ReadByte(); if (ver < 1 || ver > 3) return;
            lock (Lock)
            {
                RedAlert = r.ReadBoolean();   // 0.7.11 起这一位存红色警报（旧档里是「封城」）
                TotalInfected = r.ReadInt32(); Cured = r.ReadInt32(); Killed = r.ReadInt32(); Decayed = r.ReadInt32(); Turned = r.ReadInt32();
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) { uint id = r.ReadUInt32(); byte st = r.ReadByte(); uint until = r.ReadUInt32(); bool wd = ver >= 2 && r.ReadBoolean(); Recs[id] = new Rec { Stage = st, Until = until, Wounded = wd }; }
                if (ver >= 3)
                {
                    int nc = r.ReadInt32();
                    lock (Cops) for (int i = 0; i < nc; i++) { var c = new Cop { Cit = r.ReadUInt32(), Name = r.ReadString(), Kills = r.ReadInt32(), Shots = r.ReadInt32(), Hits = r.ReadInt32(), Saves = r.ReadInt32(), Dead = r.ReadBoolean() }; Cops[c.Cit] = c; }
                }
            }
            Debug.Log("[Zombie] 读档恢复：" + Summary());
        }
    }

    // ---------------- 游戏挂钩 ----------------
    public class Loading : LoadingExtensionBase
    {
        public override void OnLevelLoaded(LoadMode mode)
        {
            if (mode != LoadMode.LoadGame && mode != LoadMode.NewGame && mode != LoadMode.NewGameFromScenario) return;
            Z.Loaded = true;
            ZTrace.Open(); ZTrace.E("session_start", "\"version\":\"0.7.20\",\"mode\":\"" + mode + "\",\"game\":\"" + BuildConfig.applicationVersion + "\"");
            ZPanel.Create();
            try
            {
                var names = new List<string>();
                foreach (var e in Resources.FindObjectsOfTypeAll<EffectInfo>()) if (e != null && names.Count < 400) names.Add(e.name);
                names.Sort();
                Debug.Log("[Zombie] 可用特效（" + names.Count + "）：" + string.Join(" | ", names.ToArray()));
            }
            catch (Exception e) { Debug.Log("[Zombie] 列特效失败: " + e.Message); }
            Debug.Log("[Zombie] 已就绪。" + Z.Summary());
            ZExp.Start();
        }
        public override void OnLevelUnloading() { ZTrace.E("session_end"); ZTrace.Close(); Z.Loaded = false; ZPanel.Destroy(); Z.Clear(); }
    }

    public class Threading : ThreadingExtensionBase
    {
        public override void OnAfterSimulationFrame()
        {
            try { Z.Tick(); }
            catch (Exception e) { if (errors++ < 5) Debug.LogError("[Zombie] 模拟异常: " + e); }
        }
        int errors;

        public override void OnUpdate(float realTimeDelta, float simulationTimeDelta)
        {
            if (!Z.Loaded) return;
            ZTrace.FlushIfDue();
            try { ZExp.Update(); } catch (Exception e) { Debug.LogWarning("[Zombie] 实验: " + e.Message); }
            bool mod = (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
            if (!mod) return;
            if (Input.GetKeyDown(KeyCode.Z)) ZPanel.Toggle();
            if (Input.GetKeyDown(KeyCode.S)) ZPanel.SpawnAtCamera();
        }
    }

    // 0.7.14 自动实验（KiroExperiment.txt 里 zombie_shots=N）：读档 25 秒后在镜头处爆发，60 秒起每 6 秒把镜头拉近一只丧尸、截一张图，
    // 并把这只丧尸的颜色相关数据写进日志（用户 2026-12-20「丧尸完全没变色」，用来对照截图查是哪一步没生效）
    public static class ZExp
    {
        static int shots, taken; static float t0, next; static bool on, spawned; static string dir;
        public static void Start()
        {
            on = false;
            try
            {
                string d = DataLocation.localApplicationData, f = Path.Combine(d, "KiroExperiment.txt");
                if (!File.Exists(f)) return;
                var lines = File.ReadAllLines(f); long exp = 0;
                foreach (var ln in lines) if (ln.StartsWith("expires=")) long.TryParse(ln.Substring(8).Trim(), out exp);
                if (DateTime.UtcNow.Ticks > exp) return;   // 0.7.15：只认实验脚本刚写的文件，不读 .done（12-20 泄漏到玩家自己的一局）
                foreach (var ln in lines) if (ln.StartsWith("zombie_shots=")) int.TryParse(ln.Substring(13).Trim(), out shots);
                if (shots <= 0) return;
                dir = Path.Combine(d, "ZombieShots"); Directory.CreateDirectory(dir);
                on = true; spawned = false; taken = 0; t0 = Time.realtimeSinceStartup; next = t0 + 60f;
                Debug.Log($"[Zombie] 实验：25 秒后爆发，60 秒起截 {shots} 张丧尸近景到 {dir}");
            }
            catch (Exception e) { Debug.LogWarning("[Zombie] 实验读取失败: " + e.Message); }
        }
        public static void Update()
        {
            if (!on) return;
            float t = Time.realtimeSinceStartup;
            if (!spawned && t > t0 + 25f) { spawned = true; ZPanel.SpawnAtCamera(); Debug.Log("[Zombie] 实验：已在镜头处爆发"); }
            if (t < next) return;
            var cam = ToolsModifierControl.cameraController; var zs = Z.ZombieInstances;
            if (cam == null || zs == null || zs.Length == 0) { next = t + 3f; return; }
            var cm = Singleton<CitizenManager>.instance; var insts = cm.m_instances.m_buffer;
            if ((taken & 1) == 0)
            {   // 偶数步：拉近一只丧尸；奇数步：截图
                ushort i = zs[taken / 2 % zs.Length];
                var id = InstanceID.Empty; id.Citizen = insts[i].m_citizen;
                cam.SetTarget(id, insts[i].GetLastFramePosition(), true);
                cam.m_targetSize = 25f;
                Color g = Color.clear; try { g = insts[i].Info.m_citizenAI.GetColor(i, ref insts[i], InfoManager.InfoMode.None, InfoManager.SubInfoMode.Default); } catch { }
                Debug.Log($"[Zombie] 实验镜头 {taken / 2 + 1}：实体 {i} 市民 {insts[i].m_citizen} 标志 0x{(uint)insts[i].m_flags:X}（自定义颜色位={(insts[i].m_flags & CitizenInstance.Flags.CustomColor) != 0}）m_color={insts[i].m_color} GetColor={g} 当前信息视图={Singleton<InfoManager>.instance.CurrentMode} 模型={insts[i].Info?.name}");
                next = t + 2.5f;
            }
            else
            {
                string p = Path.Combine(dir, $"zombie_{DateTime.Now:HHmmss}_{taken / 2 + 1}.png");
                Application.CaptureScreenshot(p);
                Debug.Log("[Zombie] 实验截图：" + p);
                next = t + 3.5f;
                if (taken / 2 + 1 >= shots) on = false;
            }
            taken++;
        }
    }

    public class Data : SerializableDataExtensionBase
    {
        const string Key = "KiroZombieOutbreak";
        public override void OnLoadData()
        {
            try { Z.Deserialize(serializableDataManager.LoadData(Key)); }
            catch (Exception e) { Debug.LogError("[Zombie] 读档失败（疫情清零，不影响存档本身）: " + e.Message); Z.Clear(); }
        }
        public override void OnSaveData()
        {
            try { serializableDataManager.SaveData(Key, Z.Serialize()); }
            catch (Exception e) { Debug.LogError("[Zombie] 存档失败: " + e.Message); }
        }
    }

    static class Patches
    {
        const string Id = "kiro.zombieoutbreak";
        static bool done;
        static readonly Color ZColor = new Color(0.09f, 0.09f, 0.09f);

        public static void Apply()
        {
            if (done) return;
            var h = new Harmony(Id); int ok = 0, fail = 0;
            void P(Type t, string name, Type[] args, string post)
            {
                try
                {
                    var m = args == null ? t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                                         : t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, args, null);
                    if (m == null) throw new Exception("找不到方法");
                    h.Patch(m, null, new HarmonyMethod(typeof(Patches).GetMethod(post, BindingFlags.Static | BindingFlags.NonPublic)));
                    ok++;
                }
                catch (Exception e) { fail++; Debug.LogWarning($"[Zombie] 补丁失败 {t.Name}.{name}: {e.Message}"); }
            }
            P(typeof(NetManager), "EndOverlayImpl", null, nameof(OverlayPost));
            P(typeof(ToolManager), "EndOverlayImpl", null, nameof(OverlayPost));
            P(typeof(CitizenManager), "GetCitizenName", new[] { typeof(uint) }, nameof(NamePost));
            P(typeof(CitizenManager), "GetInstanceName", new[] { typeof(ushort) }, nameof(InstNamePost));
            var statusArgs = new[] { typeof(ushort), typeof(CitizenInstance).MakeByRefType(), typeof(InstanceID).MakeByRefType() };
            P(typeof(ResidentAI), "GetLocalizedStatus", statusArgs, nameof(StatusPost));
            P(typeof(TouristAI), "GetLocalizedStatus", statusArgs, nameof(StatusPost));
            // 市民信息面板走的是 (uint citizenID, ref Citizen, ref InstanceID) 这个重载（0.1.0 漏了，状态仍显示「正前往」）
            var statusArgs2 = new[] { typeof(uint), typeof(Citizen).MakeByRefType(), typeof(InstanceID).MakeByRefType() };
            P(typeof(ResidentAI), "GetLocalizedStatus", statusArgs2, nameof(StatusPost2));
            P(typeof(TouristAI), "GetLocalizedStatus", statusArgs2, nameof(StatusPost2));
            var colorArgs = new[] { typeof(ushort), typeof(CitizenInstance).MakeByRefType(), typeof(InfoManager.InfoMode), typeof(InfoManager.SubInfoMode) };
            P(typeof(ResidentAI), "GetColor", colorArgs, nameof(ColorPost));
            P(typeof(TouristAI), "GetColor", colorArgs, nameof(ColorPost));
            // 警车停车交火：PoliceCarAI 的逐帧重载（反射核过签名），交火中逐帧减速到停
            try
            {
                var vargs = new[] { typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(Vehicle.Frame).MakeByRefType(), typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(int) };
                var vm = typeof(PoliceCarAI).GetMethod("SimulationStep", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, vargs, null);
                if (vm == null) throw new Exception("找不到方法");
                h.Patch(vm, new HarmonyMethod(typeof(Patches).GetMethod(nameof(CarPrefix), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.First });
                ok++;
            }
            catch (Exception e) { fail++; Debug.LogWarning("[Zombie] 补丁失败 PoliceCarAI.SimulationStep(帧): " + e.Message); }
            // 接管移动：ResidentAI/TouristAI 的逐帧重载（反射核过：CitizenAI 三参数版调用它，再 AddToGrid+SetFrameData）
            var frameArgs = new[] { typeof(ushort), typeof(CitizenInstance).MakeByRefType(), typeof(CitizenInstance.Frame).MakeByRefType(), typeof(bool) };
            foreach (var t in new[] { typeof(ResidentAI), typeof(HumanAI) })   // 游客没有自己的帧重载，走 HumanAI
            {
                try
                {
                    var m = t.GetMethod("SimulationStep", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, frameArgs, null);
                    if (m == null) throw new Exception("找不到方法");
                    var pre = new HarmonyMethod(typeof(Patches).GetMethod(nameof(MovePrefix), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.First };
                    h.Patch(m, pre); ok++;
                }
                catch (Exception e) { fail++; Debug.LogWarning($"[Zombie] 补丁失败 {t.Name}.SimulationStep(帧): {e.Message}"); }
            }
            done = true;
            Debug.Log($"[Zombie] Patching result: {(fail == 0 ? "Success" : "Partial")}，成功 {ok}，失败 {fail}");
        }

        public static void Remove() { if (done) { new Harmony(Id).UnpatchAll(Id); done = false; } }

        internal static readonly float[] Detour = { 0f, 35f, -35f, 70f, -70f, 105f, -105f };

        // 能不能走：不在任何建筑占地范围内、不在水里
        internal static bool Walkable(Vector3 p)
        {
            var tm = Singleton<TerrainManager>.instance;
            if (tm.SampleRawHeightSmoothWithWater(p, false, 0f) > tm.SampleRawHeightSmooth(p) + 0.3f) return false;   // 水面
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer;
            float cell = BuildingManager.BUILDINGGRID_CELL_SIZE; int res = BuildingManager.BUILDINGGRID_RESOLUTION;
            int cx = Mathf.Clamp((int)(p.x / cell + res / 2f), 0, res - 1), cz = Mathf.Clamp((int)(p.z / cell + res / 2f), 0, res - 1);
            for (int z = Mathf.Max(cz - 1, 0); z <= Mathf.Min(cz + 1, res - 1); z++)
                for (int x = Mathf.Max(cx - 1, 0); x <= Mathf.Min(cx + 1, res - 1); x++)
                {
                    ushort b = bm.m_buildingGrid[z * res + x]; int guard = 0;
                    while (b != 0 && guard++ < 49152)
                    {
                        if ((bs[b].m_flags & Building.Flags.Created) != 0)
                        {
                            var info = bs[b].Info;
                            if (info != null && !(info.m_buildingAI is ParkAI))   // 公园可以穿
                            {
                                // 建筑占地：m_cellWidth × m_cellLength 格（每格 8 米），按 m_angle 旋转
                                Vector3 rel = p - bs[b].m_position;
                                float c = Mathf.Cos(bs[b].m_angle), sn = Mathf.Sin(bs[b].m_angle);
                                float lx = rel.x * c + rel.z * sn, lz = -rel.x * sn + rel.z * c;
                                float hw = info.m_cellWidth * 4f - 1f, hl = info.m_cellLength * 4f - 1f;
                                if (Mathf.Abs(lx) < hw && Mathf.Abs(lz) < hl) return false;
                            }
                        }
                        b = bs[b].m_nextGridBuilding;
                    }
                }
            return true;
        }

        static bool CarPrefix(ushort vehicleID, ref Vehicle.Frame frameData)
        {
            if (!Z.Engaged[vehicleID]) return true;
            Vector3 face = Z.FaceOf(vehicleID);
            if (face != Vector3.zero)
            {
                // 车身横过来，侧面对着丧尸，当掩体
                var want = Quaternion.LookRotation(Vector3.Cross(Vector3.up, face));
                if (Quaternion.Angle(frameData.m_rotation, want) > 90f) want = Quaternion.LookRotation(-Vector3.Cross(Vector3.up, face));
                frameData.m_rotation = Quaternion.RotateTowards(frameData.m_rotation, want, 6f);
            }
            var v = frameData.m_velocity * 0.7f;            // 刹车：每帧速度降 30%，几帧内停稳
            if (v.sqrMagnitude < 0.0004f) v = Vector3.zero;
            frameData.m_position += v;
            frameData.m_velocity = v;
            frameData.m_swayVelocity = Vector3.zero;
            return false;
        }

        static int moveErr;
        static bool MovePrefix(ushort instanceID, ref CitizenInstance citizenData, ref CitizenInstance.Frame frameData)
        {
            byte st = Z.InstState[instanceID];
            if (st == 0) return true;
            try
            {
                if (citizenData.m_citizen != Z.InstCitizen[instanceID] || (citizenData.m_flags & CitizenInstance.Flags.Created) == 0) { Z.InstState[instanceID] = 0; return true; }
                if ((citizenData.m_flags & (CitizenInstance.Flags.Underground | CitizenInstance.Flags.Transition)) != 0 || frameData.m_underground) return true;   // 地铁、过渡中交还原版
                uint now = Singleton<SimulationManager>.instance.m_currentFrameIndex;
                uint dt = Z.LastMove[instanceID] == 0 ? 1 : Math.Min(now - Z.LastMove[instanceID], 16u);
                Z.LastMove[instanceID] = now;
                if (st == 4)
                {
                    frameData.m_velocity = Vector3.zero;
                    frameData.m_rotation = Z.LieRot[instanceID];
                    Vector3 lp = frameData.m_position; lp.y = Singleton<TerrainManager>.instance.SampleDetailHeight(lp) + 0.15f; frameData.m_position = lp;
                    return false;   // 尸体：平躺不动
                }
                if (st == 2) { frameData.m_velocity = Vector3.zero; return false; }   // 被抓住：原地不动
                if (st == 5) { Z.MoveWalker(instanceID, ref frameData, Settings.I.OfficerSpeed, dt); return false; }
                if (st == 3 && now < Z.FallUntil[instanceID]) { frameData.m_velocity = Vector3.zero; return false; }   // 摔在地上
                if (st == 3)
                {
                    Vector3 away = frameData.m_position - Z.ChaseDest[instanceID]; away.y = 0;
                    if (away.sqrMagnitude < 0.01f) away = frameData.m_rotation * Vector3.forward;
                    ushort rfb = Z.Refuge[instanceID];   // 0.7.16：附近有警察局就往警局跑，不再只是背对丧尸
                    if (rfb != 0) { Vector3 tb = Singleton<BuildingManager>.instance.m_buildings.m_buffer[rfb].m_position - frameData.m_position; tb.y = 0; if (tb.sqrMagnitude > 0.01f) away = tb; }
                    float sp = Z.FleeSpeed[instanceID] * Z.FleeFactor(instanceID, now) * Z.MetersPerFramePerSpeed * dt;
                    if (frameData.m_position.y - Singleton<TerrainManager>.instance.SampleDetailHeight(frameData.m_position) > 2f) return true;   // 桥上交还原版
                    Vector3 v = Vector3.zero; bool ok2 = false;
                    foreach (float ang in Detour) { Vector3 d = Quaternion.Euler(0, ang, 0) * away.normalized; if (Walkable(frameData.m_position + d * Mathf.Max(sp, 1.5f))) { v = d * sp; ok2 = true; break; } }
                    if (!ok2) return true;   // 无路可逃：这一步交还原版
                    Vector3 np = frameData.m_position + v;
                    np.y = Mathf.Lerp(frameData.m_position.y, Singleton<TerrainManager>.instance.SampleDetailHeight(np), 0.5f);
                    frameData.m_position = np; frameData.m_velocity = dt > 0 ? v / dt : Vector3.zero;
                    if (v.sqrMagnitude > 1e-6f) frameData.m_rotation = Quaternion.LookRotation(new Vector3(v.x, 0, v.z));
                    frameData.m_insideBuilding = false;
                    return false;
                }
                if (st == 1) { if (!Z.MoveWalker(instanceID, ref frameData, Settings.I.ZombieSpeed, dt)) return true; return false; }
                Vector3 pos = frameData.m_position, to = Z.ChaseDest[instanceID] - pos; to.y = 0;
                // 在桥上/高架上（离地面 2 米以上）：交还原版沿人行道走，免得从桥上掉下去
                if (pos.y - Singleton<TerrainManager>.instance.SampleDetailHeight(pos) > 2f) return true;
                float step = Settings.I.ZombieSpeed * Z.MetersPerFramePerSpeed * dt;
                Vector3 vel = Vector3.zero;
                if (to.sqrMagnitude > 0.25f)
                {
                    Vector3 dir = to.normalized; float len = Mathf.Min(step, to.magnitude);
                    // 前方是楼或水：依次试 ±35°、±70°、±105° 绕开；都不通就交还原版走这一步
                    bool found = false;
                    foreach (float ang in Detour)
                    {
                        Vector3 d = Quaternion.Euler(0, ang, 0) * dir;
                        if (Walkable(pos + d * Mathf.Max(len, 1.5f))) { vel = d * len; found = true; break; }
                    }
                    if (!found) return true;
                }
                pos += vel;
                float ground = Singleton<TerrainManager>.instance.SampleDetailHeight(pos);
                pos.y = Mathf.Lerp(pos.y, ground, 0.5f);
                frameData.m_position = pos;
                frameData.m_velocity = dt > 0 ? vel / dt : Vector3.zero;
                if (vel.sqrMagnitude > 1e-6f) frameData.m_rotation = Quaternion.LookRotation(new Vector3(vel.x, 0, vel.z));
                frameData.m_insideBuilding = false;
                return false;
            }
            catch (Exception e) { if (moveErr++ < 5) Debug.LogError("[Zombie] 移动异常（交还原版）: " + e); Z.InstState[instanceID] = 0; return true; }
        }

        static int lastFrame = -1;
        static void OverlayPost(RenderManager.CameraInfo cameraInfo)
        {
            if (!Z.Loaded || !Settings.I.Rings) return;
            if (Time.frameCount == lastFrame) return; lastFrame = Time.frameCount;
            Z.OverlayCalls++;
            var fx = Singleton<RenderManager>.instance.OverlayEffect;
            var arr = Z.ZombieInstances;
            var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
            float pulse = 1f + 0.25f * Mathf.Sin(Time.realtimeSinceStartup * 6f);
            var red = new Color(1f, 0.05f, 0.05f, 0.9f);
            int n = Mathf.Min(arr.Length, 3000);
            for (int i = 0; i < n; i++)
            {
                ushort k = arr[i];
                if ((insts[k].m_flags & CitizenInstance.Flags.Created) == 0) continue;
                Vector3 p = insts[k].GetSmoothPosition(k);
                fx.DrawCircle(cameraInfo, red, p, Settings.I.RingSize, p.y - 20f, p.y + 20f, false, true);
            }
            uint fnow = Singleton<SimulationManager>.instance.m_currentFrameIndex;
            Z.Shot[] shots; try { lock (Z.ShotList) shots = Z.ShotList.ToArray(); } catch { shots = new Z.Shot[0]; }
            foreach (var sh in shots)
            {
                float t = Mathf.Clamp01((fnow - sh.F) / 14f);
                var c = sh.Hit ? new Color(1f, 0.9f, 0.2f, 1f - t) : new Color(1f, 1f, 0.6f, 0.6f * (1f - t));
                float lo = Mathf.Min(sh.A.y, sh.B.y) - 10f, hi = Mathf.Max(sh.A.y, sh.B.y) + 10f;
                fx.DrawSegment(cameraInfo, c, new ColossalFramework.Math.Segment3(sh.A, sh.B), 0.8f, 0f, lo, hi, false, true);
                fx.DrawCircle(cameraInfo, new Color(1f, 0.8f, 0.1f, 1f - t), sh.A, 3f, lo, hi, false, true);   // 枪口火光
            }
            Vector4[] marks; try { lock (Z.DeathMarks) marks = Z.DeathMarks.ToArray(); } catch { marks = new Vector4[0]; }
            foreach (var d in marks)
            {
                var p = new Vector3(d.x, d.y, d.z);
                float age = fnow - (uint)d.w;
                // 0.7.16：死亡/破门的扩散白圈去掉（用户 2026-12-22），只留血迹
                float bt = Mathf.Clamp01(age / 1800f);   // 血迹 30 秒淡出
                fx.DrawCircle(cameraInfo, new Color(0.45f, 0f, 0f, 0.85f * (1f - bt)), p, 3.5f, p.y - 5f, p.y + 5f, false, true);
            }
            KeyValuePair<ushort, ushort>[] grabs;
            try { grabs = new List<KeyValuePair<ushort, ushort>>(Z.grabbedBy). ToArray(); } /* 不加锁：撞上并发修改就跳过这一帧 */ catch { grabs = new KeyValuePair<ushort, ushort>[0]; }
            bool blink = ((int)(Time.realtimeSinceStartup * 8f) & 1) == 0;
            foreach (var g in grabs)
            {
                Vector3 a = insts[g.Key].GetSmoothPosition(g.Key), b = insts[g.Value].GetSmoothPosition(g.Value);
                fx.DrawSegment(cameraInfo, new Color(0.8f, 0f, 0f, 0.95f), new ColossalFramework.Math.Segment3(a + Vector3.up, b + Vector3.up), 1.2f, 0f, a.y - 10f, a.y + 10f, false, true);
                fx.DrawCircle(cameraInfo, blink ? new Color(1f, 0.85f, 0f, 0.95f) : new Color(1f, 0f, 0f, 0.95f), a, 6f, a.y - 10f, a.y + 10f, false, true);
            }
            var ol = Z.OfficerList(); var blue = new Color(0.2f, 0.45f, 1f, 0.9f);
            foreach (var k in ol) { if ((insts[k].m_flags & CitizenInstance.Flags.Created) == 0) continue; Vector3 p = insts[k].GetSmoothPosition(k); fx.DrawCircle(cameraInfo, blue, p, Settings.I.RingSize * 0.6f, p.y - 20f, p.y + 20f, false, true); }
            // 0.7.16：抓伤者不再画橙圈（用户 2026-12-22）
            var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
            var sg = Z.SiegedBuildings; var sc = new Color(0.9f, 0.3f, 0.9f, 0.55f);
            for (int i = 0; i < sg.Length && i < 2000; i++) { Vector3 p = bs[sg[i]].m_position; fx.DrawCircle(cameraInfo, sc, p, 24f, p.y - 40f, p.y + 60f, false, true); }
            var bl = Z.ZombieBuildings;
            var dark = new Color(0.6f, 0f, 0.6f, 0.6f);
            for (int i = 0; i < bl.Length && i < 2000; i++)
            {
                Vector3 p = bs[bl[i]].m_position;
                fx.DrawCircle(cameraInfo, dark, p, 30f * pulse, p.y - 40f, p.y + 60f, false, true);
            }
        }

        static void NamePost(uint citizenID, ref string __result)
        {
            byte st = Z.StageOf(citizenID);
            byte ist = Z.InstStateOfCitizen(citizenID);
            if (st == Z.Zombie) __result = "丧尸·" + __result;
            else if (ist == 2) __result = "（被抓）" + __result;
            else if (ist == 3) __result = "（逃跑中）" + __result;
            else if (ist == 4) __result = "（已死亡）" + __result;
            else if (st == Z.Infected && Z.IsWounded(citizenID)) __result = "（抓伤）" + __result;
            else if (st == Z.Infected && Settings.I.ShowInfected) __result = "（已感染）" + __result;
        }

        static void InstNamePost(ushort instanceID, ref string __result)
        {
            uint c = Singleton<CitizenManager>.instance.m_instances.m_buffer[instanceID].m_citizen;
            if (c != 0) NamePost(c, ref __result);
        }

        static void StatusPost(ref CitizenInstance data, ref InstanceID target, ref string __result) => Status(data.m_citizen, ref target, ref __result);
        static void StatusPost2(uint citizenID, ref InstanceID target, ref string __result) => Status(citizenID, ref target, ref __result);

        static void Status(uint citizen, ref InstanceID target, ref string __result)
        {
            byte st = Z.StageOf(citizen);
            byte ist = Z.InstStateOfCitizen(citizen);
            if (st != Z.Zombie && ist == 5) { __result = "警员：下车步行围剿丧尸"; target = InstanceID.Empty; return; }
            if (st != Z.Zombie && ist == 2) { __result = "被丧尸抓住了！正在挣扎"; target = InstanceID.Empty; return; }
            if (st != Z.Zombie && ist == 4) { __result = "已死亡（倒在街头）"; target = InstanceID.Empty; return; }
            if (st != Z.Zombie && ist == 3) { __result = Z.IsWounded(citizen) ? "被抓伤了！正在逃离丧尸，找地方躲" : "看到丧尸！正在拼命逃跑"; target = InstanceID.Empty; return; }
            if (st == Z.Zombie)
            {
                if (target.Building != 0) __result = "丧尸：扑向猎物所在 ";       // 面板会在后面接上目标楼名
                else { __result = "丧尸：游荡猎食中"; target = InstanceID.Empty; }
            }
            else if (st == Z.Infected && Z.IsWounded(citizen)) __result = "被丧尸抓伤，急需送医 · " + __result;
            else if (st == Z.Infected && Settings.I.ShowInfected) __result = "已感染（潜伏期）· " + __result;
        }

        static void ColorPost(ref CitizenInstance data, InfoManager.InfoMode infoMode, ref Color __result)
        {
            if (infoMode == InfoManager.InfoMode.None && Settings.I.Tint && Z.StageOf(data.m_citizen) == Z.Zombie) __result = ZColor;
        }
    }

    // ---------------- 面板 ----------------
    // 面板右下角拖拉改大小（UI 单位 = 屏幕像素 × fixedHeight/Screen.height）
    public class Sizer
    {
        bool on; Vector3 start; Vector2 startSize; readonly UIPanel p; readonly Vector2 min;
        public Sizer(UIPanel panel, UIButton handle, Vector2 minSize)
        {
            p = panel; min = minSize;
            handle.eventMouseDown += (c, e) => { on = true; start = Input.mousePosition; startSize = p.size; };
        }
        // 返回 true = 这一帧大小变了；松开鼠标时 done=true
        public bool Update(out bool done)
        {
            done = false; if (!on) return false;
            if (!Input.GetMouseButton(0)) { on = false; done = true; return false; }
            var v = p.GetUIView(); float ratio = v != null ? v.fixedHeight / (float)Screen.height : 1f;
            Vector3 d = Input.mousePosition - start;
            var ns = new Vector2(Mathf.Max(min.x, startSize.x + d.x * ratio), Mathf.Max(min.y, startSize.y - d.y * ratio));
            if (ns == p.size) return false;
            p.size = ns; return true;
        }
        public static UIButton Handle(UIPanel p)
        {
            var b = p.AddUIComponent<UIButton>(); b.width = 18; b.height = 18; b.text = "◢"; b.textScale = 0.8f; b.tooltip = "拖动改变面板大小";
            b.normalBgSprite = "ButtonMenu"; b.hoveredBgSprite = "ButtonMenuHovered"; return b;
        }
    }

    public class ZPanel : UIPanel
    {
        static ZPanel inst;
        UILabel label, legend; UIButton lockBtn; float next; RoundBubble roundBtn;
        readonly List<UIButton> feed = new List<UIButton>();
        readonly List<Vector3> feedPos = new List<Vector3>();
        readonly List<InstanceID> feedId = new List<InstanceID>();
        readonly List<UILabel> tags = new List<UILabel>();

        public static void Create()
        {
            if (inst != null) return;
            inst = (ZPanel)UIView.GetAView().AddUIComponent(typeof(ZPanel));
        }
        public static void Destroy()
        {
            if (inst == null) return;
            foreach (var t in inst.tags) if (t != null) UnityEngine.Object.Destroy(t.gameObject);
            foreach (var t in inst.bubbles) if (t != null) UnityEngine.Object.Destroy(t.gameObject);
            if (inst.src != null) UnityEngine.Object.Destroy(inst.src.gameObject);
            if (inst.roundBtn != null) UnityEngine.Object.Destroy(inst.roundBtn.gameObject);
            UnityEngine.Object.Destroy(inst.gameObject); inst = null;
        }
        public static void Toggle() { if (inst == null) return; if (Settings.I.PanelCollapsed && inst.roundBtn != null) inst.roundBtn.isVisible = !inst.roundBtn.isVisible; else inst.isVisible = !inst.isVisible; }

        public static void SpawnAtCamera()
        {
            var cam = UnityEngine.Object.FindObjectOfType<CameraController>();
            Vector3 pos = cam != null ? cam.m_targetPosition : Vector3.zero;
            int n = (int)Settings.I.SpawnCount;
            Singleton<SimulationManager>.instance.AddAction(() =>
            {
                lock (Z.Lock) Z.SpawnNear(pos, n, Singleton<SimulationManager>.instance.m_currentFrameIndex);
            });
        }

        public override void Start()
        {
            base.Start();
            backgroundSprite = "MenuPanel2"; width = 340; height = FullHeight; isVisible = true;
            relativePosition = new Vector3(Settings.I.PanelX, Settings.I.PanelY);
            // 0.6.6：整块面板都能拖（拖手柄铺满面板、最先加入放在最底层；文字标签不接收鼠标，鼠标会穿到拖手柄上；按钮照常点）
            var drag = AddUIComponent<UIDragHandle>(); drag.width = width; drag.height = FullHeight; drag.relativePosition = Vector3.zero; drag.target = this;
            drag.eventMouseUp += (c, p) => { ClampOnScreen(); Settings.I.PanelX = relativePosition.x; Settings.I.PanelY = relativePosition.y; Settings.Save(); };
            dragHandle = drag;
            var title = AddUIComponent<UILabel>(); title.isInteractive = false; title.text = "丧尸爆发"; title.textScale = 1.1f; title.relativePosition = new Vector3(12, 10);
            fixedParts.Add(drag); fixedParts.Add(title);
            collapseBtn = AddUIComponent<UIButton>();
            collapseBtn.width = 28; collapseBtn.height = 26; collapseBtn.relativePosition = new Vector3(width - 36, 6); collapseBtn.textScale = 1f;
            collapseBtn.normalBgSprite = "ButtonMenu"; collapseBtn.hoveredBgSprite = "ButtonMenuHovered"; collapseBtn.pressedBgSprite = "ButtonMenuPressed";
            collapseBtn.tooltip = "折叠 / 展开面板";
            collapseBtn.eventClick += (c, p) => { Settings.I.PanelCollapsed = !Settings.I.PanelCollapsed; Settings.Save(); ApplyCollapse(); };
            fixedParts.Add(collapseBtn);
            label = AddUIComponent<UILabel>(); label.isInteractive = false; label.relativePosition = new Vector3(12, 40); label.textScale = 0.8f; label.autoSize = true;
            // 0.6.4：四个按钮排一行。0.5.x 的「全部治愈」放在图例同一高度，图例标签自动变宽后盖住了它 → 点不到
            AddButton("镜头处爆发", 12, 160, SpawnAtCamera, 78);
            lockBtn = AddButton("红色警报", 92, 160, () =>
            {
                Z.RedAlert = !Z.RedAlert;
                Z.Log(Z.RedAlert ? "红色警报！城市服务员工不分班次全部到岗" : "红色警报解除，城市服务恢复排班", Vector3.zero, Z.RedAlert ? Z.EvRed : Z.EvGreen);
                Debug.Log("[Zombie] 红色警报 " + (Z.RedAlert ? "开" : "关"));
            }, 78);
            AddButton("找丧尸", 172, 160, FindOne, 78);
            AddButton("全部治愈", 252, 160, () => Singleton<SimulationManager>.instance.AddAction(Z.CureAll), 78);
            legend = AddUIComponent<UILabel>(); legend.relativePosition = new Vector3(12, 198); legend.textScale = 0.7f;
            legend.autoSize = false; legend.wordWrap = true; legend.width = 316; legend.height = 96; legend.isInteractive = false;
            legend.text = "（按住面板空白处可拖动）图例：黑色小人+红圈=丧尸\n红线+闪圈=正在被抓　黄线=警察开枪\n紫圈=被丧尸围攻的楼\n蓝色小人+蓝圈=警员：警车停下后警员持枪下车搜索、追击，打死正在咬人的丧尸能救人；警员也会被抓咬\n附近有警察局时，逃跑的人往警察局里躲；抓伤者会就近进楼等救护车\n深红点=血迹　「犯罪率过高」=丧尸报警";
            feedTitle = AddUIComponent<UILabel>(); var ft = feedTitle; ft.isInteractive = false; ft.text = "事件播报（点一条跳过去）"; ft.textScale = 0.8f; ft.relativePosition = new Vector3(12, 300); ft.isInteractive = false;
            for (int i = 0; i < 10; i++)
            {
                var b = AddUIComponent<UIButton>();
                b.width = 316; b.height = 26; b.relativePosition = new Vector3(12, 322 + i * 27);
                b.textScale = 0.72f; b.textHorizontalAlignment = UIHorizontalAlignment.Left; b.textPadding = new RectOffset(6, 4, 5, 0);
                b.normalBgSprite = "ButtonMenu"; b.hoveredBgSprite = "ButtonMenuHovered"; b.isVisible = false;
                int idx = i; b.eventClick += (c, p) => Jump(idx);
                feed.Add(b); feedPos.Add(Vector3.zero); feedId.Add(InstanceID.Empty);
            }
            profBtn = AddButton("警员档案", 240, 296, () => showProf = !showProf, 88);
            profBtn.height = 22;
            sizer = Sizer.Handle(this); resize = new Sizer(this, sizer, new Vector2(340, 320)); fixedParts.Add(sizer);
            size = new Vector2(Mathf.Max(340, Settings.I.PanelW), Mathf.Max(320, Settings.I.PanelH));
            roundBtn = RoundBubble.Create("ZombieOutbreak", "尸", "丧尸爆发", () => { Settings.I.PanelCollapsed = false; Settings.Save(); ApplyCollapse(); });
            Layout();
            ApplyCollapse();
        }

        Sizer resize; UIButton sizer; int feedRows = 10;
        void Layout()
        {
            dragHandle.width = width; dragHandle.height = height;
            collapseBtn.relativePosition = new Vector3(width - 36, 6);
            legend.width = width - 24;
            profBtn.relativePosition = new Vector3(width - 100, 296);
            feedRows = Mathf.Clamp((int)((height - 330) / 27), 0, feed.Count);
            for (int i = 0; i < feed.Count; i++) feed[i].width = width - 24;
            sizer.relativePosition = new Vector3(width - 20, height - 20);
        }

        UILabel feedTitle; UIButton profBtn; bool showProf;

        const float FullHeight = 600f, CollapsedHeight = 40f;
        UIDragHandle dragHandle;
        void ClampOnScreen()
        {
            var v = GetUIView(); if (v == null) return;
            var res = v.GetScreenResolution();
            relativePosition = new Vector3(Mathf.Clamp(relativePosition.x, 0, Mathf.Max(0, res.x - 60)), Mathf.Clamp(relativePosition.y, 0, Mathf.Max(0, res.y - 40)));
        }
        UIButton collapseBtn; readonly List<UIComponent> fixedParts = new List<UIComponent>();
        UILabel mini;
        public static void ResetPos() { if (inst != null) { inst.relativePosition = new Vector3(80, 120); if (inst.roundBtn != null) inst.roundBtn.ResetPos(); inst.ApplyCollapse(); } }
        void ApplyCollapse()
        {
            bool col = Settings.I.PanelCollapsed;
            foreach (var c in components) if (!fixedParts.Contains(c) && c != mini) c.isVisible = !col;
            height = col ? CollapsedHeight : Mathf.Max(320, Settings.I.PanelH);
            if (dragHandle != null) dragHandle.height = height;
            if (sizer != null) { sizer.isVisible = !col; Layout(); }
            ClampOnScreen();
            collapseBtn.text = col ? "＋" : "－";
            if (mini == null) { mini = AddUIComponent<UILabel>(); mini.isInteractive = false; mini.textScale = 0.75f; mini.relativePosition = new Vector3(110, 13); fixedParts.Add(mini); }
            mini.isVisible = col;
            if (!col) foreach (var b in feed) b.isVisible = false;   // 播报按钮由 Update 按需显示
            if (roundBtn != null) roundBtn.Apply(this, col);   // 折叠 = 只剩小圆圈
        }

        readonly uint[] profCit = new uint[16];

        // 警员此刻在哪（给档案行显示）
        static string WhereIs(uint c)
        {
            var cits = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
            if ((cits[c].m_flags & Citizen.Flags.Created) == 0) return "已不在城市";
            if (cits[c].Dead) return "遗体待收";
            if (cits[c].m_instance != 0) return Z.InstState[cits[c].m_instance] == 5 ? "在街上执勤" : "在路上";
            switch (cits[c].CurrentLocation) { case Citizen.Location.Work: return "在警局"; case Citizen.Location.Home: return "在家"; default: return "在外面"; }
        }

        // 0.7.7：按市民定位——在街上就跟着人；否则跳到他此刻所在的楼；都没有就跳警局或家（不再用事件的旧坐标）
        void JumpCop(uint c)
        {
            var cam = ToolsModifierControl.cameraController; if (cam == null || c == 0) return;
            var cm = Singleton<CitizenManager>.instance; var cits = cm.m_citizens.m_buffer;
            if ((cits[c].m_flags & Citizen.Flags.Created) == 0) { Debug.Log("[Zombie] 档案定位：这名警员已不在城市"); return; }
            ushort i = cits[c].m_instance;
            if (i != 0 && (cm.m_instances.m_buffer[i].m_flags & CitizenInstance.Flags.Created) != 0)
            { var id = InstanceID.Empty; id.Citizen = c; cam.SetTarget(id, cm.m_instances.m_buffer[i].GetLastFramePosition(), true); return; }
            ushort b = cits[c].GetBuildingByLocation(); if (b == 0) b = cits[c].m_workBuilding; if (b == 0) b = cits[c].m_homeBuilding;
            if (b != 0) { var id = InstanceID.Empty; id.Building = b; cam.SetTarget(id, Singleton<BuildingManager>.instance.m_buildings.m_buffer[b].m_position, true); }
        }

        void Jump(int idx)
        {
            if (showProf) { if (idx < profCit.Length) JumpCop(profCit[idx]); return; }
            var cam = ToolsModifierControl.cameraController; if (cam == null || idx >= feedPos.Count) return;
            // 0.5.3 用空对象调 SetTarget，游戏不理 → 跳不过去。现在：有对象就跟对象，没有就直接改镜头目标位置
            if (!feedId[idx].IsEmpty) { cam.SetTarget(feedId[idx], feedPos[idx], true); return; }
            cam.ClearTarget();
            cam.m_targetPosition = feedPos[idx];
            cam.m_targetSize = Mathf.Min(cam.m_targetSize, 300f);
        }

        int findIdx;
        void FindOne()
        {
            var cam = ToolsModifierControl.cameraController; if (cam == null) return;
            // 0.5.4：不再用实体快照（编号会被回收给路人），直接从疫情记录里按「市民」挑，并当场核对
            var cm = Singleton<CitizenManager>.instance; var cits = cm.m_citizens.m_buffer; var insts = cm.m_instances.m_buffer;
            var list = new List<uint>();
            lock (Z.Lock) foreach (var kv in Z.Recs) if (kv.Value.Stage == Z.Zombie) list.Add(kv.Key);
            for (int tries = 0; tries < list.Count; tries++)
            {
                uint c = list[findIdx++ % list.Count];
                ushort k = cits[c].m_instance;
                if (k == 0 || (insts[k].m_flags & CitizenInstance.Flags.Created) == 0 || insts[k].m_citizen != c) continue;   // 在楼里/车上，没有街上的身体
                var id = InstanceID.Empty; id.Citizen = c;
                cam.SetTarget(id, insts[k].GetLastFramePosition(), true);
                Debug.Log($"[Zombie] 找丧尸：跳到市民 {c}（实体 {k}），记录阶段={Z.StageOf(c)}");
                return;
            }
            var b = Z.ZombieBuildings;
            if (b.Length > 0)
            {
                ushort bk = b[findIdx++ % b.Length];
                var id = InstanceID.Empty; id.Building = bk;
                cam.SetTarget(id, Singleton<BuildingManager>.instance.m_buildings.m_buffer[bk].m_position, true);
                return;
            }
            Debug.Log("[Zombie] 找丧尸：街上没有丧尸。" + Z.Summary());
        }

        UIButton AddButton(string text, float x, float y, Action click, float w = 100f)
        {
            var b = AddUIComponent<UIButton>();
            b.text = text; b.textScale = 0.75f; b.width = w; b.height = 30; b.relativePosition = new Vector3(x, y);
            b.normalBgSprite = "ButtonMenu"; b.hoveredBgSprite = "ButtonMenuHovered"; b.pressedBgSprite = "ButtonMenuPressed";
            b.eventClick += (c, p) => click();
            return b;
        }

        public override void Update()
        {
            base.Update();
            bool done;
            if (resize != null && resize.Update(out done)) { Layout(); next = 0; }
            if (resize != null) { resize.Update(out done); if (done) { Settings.I.PanelW = width; Settings.I.PanelH = height; Settings.Save(); } }
            try { PlaySounds(); } catch (Exception e) { if (tagErr++ < 3) Debug.LogWarning("[Zombie] 音效异常: " + e.Message); }
            try { UpdateTags(); } catch (Exception e) { if (tagErr++ < 3) Debug.LogWarning("[Zombie] 标签异常: " + e.Message); }
            if (Time.realtimeSinceStartup < next || label == null) return;
            next = Time.realtimeSinceStartup + 0.5f;
            int inf = 0, zom = 0;
            lock (Z.Lock) foreach (var r in Z.Recs.Values) { if (r.Stage == Z.Zombie) zom++; else inf++; }
            string phase = zom == 0 && inf == 0 ? "平安" : zom < 20 ? "零号病人" : zom < 200 ? "扩散中" : zom < 1000 ? "全城蔓延" : "城市崩溃";
            label.text = $"阶段：{phase}　红色警报：{(Z.RedAlert ? "开（服务员工全员到岗）" : "关")}\n丧尸 {zom}　潜伏/抓伤 {inf}\n被抓 {Z.Grabs}　咬死 {Z.Bitten}　当场尸变 {Z.GrabTurns}　救下 {Z.Rescued}\n抓伤 {Z.Wounded}　医院救活 {Z.Treated}　破门 {Z.Breaches}\n报警 {Z.Reports}　开枪 {Z.Shots}　击毙 {Z.Killed}　警员殉职 {Z.CopsKilled}　警员尸变 {Z.CopsTurned}\nCtrl+Shift+Z 隐藏面板";
            if (lockBtn != null) lockBtn.text = Z.RedAlert ? "解除警报" : "红色警报";
            if (mini != null) mini.text = $"丧尸 {zom}　{phase}"; if (roundBtn != null && mini != null) roundBtn.SetSummary(mini.text);
            if (Settings.I.PanelCollapsed) return;
            if (profBtn != null) profBtn.text = showProf ? "事件播报" : "警员档案";
            if (feedTitle != null) feedTitle.text = showProf ? "警员档案（按击毙数）" : "事件播报（点一条跳过去）";
            if (showProf)
            {
                var cops = Z.CopTop();
                for (int i = 0; i < feed.Count; i++)
                {
                    bool show = i < cops.Length && i < feedRows; feed[i].isVisible = show; if (!show) continue;
                    var c = cops[i]; int lv = Z.LevelOf(c);
                    feed[i].text = $"{c.Name}　{Z.LvName[lv]}　击毙 {c.Kills}　命中 {(c.Shots > 0 ? c.Hits * 100 / c.Shots : 0)}%　救人 {c.Saves}{(c.Dead ? "　【殉职】" : "")}";
                    feed[i].textColor = c.Dead ? new Color(0.7f, 0.7f, 0.7f) : lv == 3 ? new Color(1f, 0.85f, 0.3f) : lv == 2 ? new Color(0.6f, 0.9f, 1f) : Color.white;
                    feedPos[i] = Vector3.zero; feedId[i] = InstanceID.Empty; profCit[i] = c.Cit;
                    feed[i].text += "　" + (c.Gone != null ? "已不在城市：" + c.Gone : WhereIs(c.Cit) + "（点击定位）");
                }
                return;
            }
            Z.Ev[] evs; lock (Z.Events) evs = Z.Events.ToArray();
            for (int i = 0; i < feed.Count; i++)
            {
                int e = evs.Length - 1 - i;
                bool show = Settings.I.ShowFeed && e >= 0 && i < feedRows;
                feed[i].isVisible = show;
                if (!show) continue;
                feed[i].text = $"{evs[e].When}  {evs[e].Text}"; feed[i].textColor = evs[e].Col; feed[i].hoveredTextColor = Color.white;
                feedPos[i] = evs[e].Pos; feedId[i] = evs[e].Id;
            }
        }

        AudioSource src; AudioClip[] clips;
        static AudioClip Make(string name, float secs, Func<float, float> wave)
        {
            int rate = 22050, n = (int)(rate * secs); var d = new float[n];
            for (int i = 0; i < n; i++) d[i] = Mathf.Clamp(wave(i / (float)rate), -1f, 1f);
            var c = AudioClip.Create(name, n, 1, rate, false); c.SetData(d, 0); return c;
        }
        void InitAudio()
        {
            var go = new GameObject("ZombieAudio"); src = go.AddComponent<AudioSource>(); src.spatialBlend = 0f; src.playOnAwake = false;
            var rng = new System.Random(7);
            Func<float> noise = () => (float)(rng.NextDouble() * 2 - 1);
            clips = new[] {
                // 0 尖叫：频率上扬再回落的颤音
                Make("scream", 0.55f, t => { float ph = 2 * Mathf.PI * (1300f * t - 600f * t * t); float env = Mathf.Min(1f, t * 30f) * Mathf.Clamp01((0.55f - t) * 5f); return env * (0.35f * Mathf.Sin(ph) + 0.15f * Mathf.Sin(2 * ph) + 0.12f * noise()); }),
                // 1 枪声：噪声爆音快速衰减
                Make("shot", 0.35f, t => noise() * Mathf.Exp(-t * 28f) + 0.4f * Mathf.Sin(2 * Mathf.PI * 90f * t) * Mathf.Exp(-t * 18f)),
                // 2 破门：低沉撞击
                Make("breach", 0.6f, t => (0.7f * Mathf.Sin(2 * Mathf.PI * 55f * t) + 0.5f * noise()) * Mathf.Exp(-t * 7f)),
                // 3 惨叫：低一点、带嘶哑
                Make("death", 0.9f, t => { float f = 520f - 250f * t; return 0.45f * Mathf.Sin(2 * Mathf.PI * f * t) * Mathf.Clamp01((0.9f - t) * 3f) * Mathf.Min(1f, t * 15f) + 0.15f * noise() * Mathf.Clamp01((0.9f - t) * 3f); }),
                // 4 步枪：比手枪更脆的高频爆裂 + 更沉的低频冲击 + 约 0.13 秒后的街道回声，整体更长更响
                Make("rifle", 0.7f, t => {
                    float crack = noise() * Mathf.Exp(-t * 60f) * 1.1f;
                    float boom = 0.7f * Mathf.Sin(2 * Mathf.PI * 55f * t) * Mathf.Exp(-t * 9f);
                    float te = t - 0.13f; float echo = te > 0 ? 0.35f * noise() * Mathf.Exp(-te * 14f) : 0f;
                    return crack + boom + echo; }) };
            shouts = LoadShouts();
        }
        // 0.7.16 惊呼：读 mod 目录 Sounds\*.wav（16 位 PCM），各文件统一拉到峰值 0.9；读不到就退回合成尖叫
        AudioClip[] shouts;
        static AudioClip[] LoadShouts()
        {
            var list = new List<AudioClip>(); string dir = null;
            try
            {
                foreach (var p in ColossalFramework.Plugins.PluginManager.instance.GetPluginsInfo())
                    if (p.userModInstance is Mod) { dir = Path.Combine(p.modPath, "Sounds"); break; }
                if (dir != null && Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.wav")) { var c = LoadWav(f); if (c != null) list.Add(c); else Debug.LogWarning("[Zombie] 惊呼音效读不了（要 16 位 PCM wav）: " + f); }
            }
            catch (Exception e) { Debug.LogWarning("[Zombie] 读惊呼音效失败: " + e.Message); }
            Debug.Log($"[Zombie] 惊呼音效：{dir} 读到 {list.Count} 个");
            return list.ToArray();
        }
        internal static AudioClip LoadWav(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 44 || Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE") return null;
            int ch = 0, rate = 0, bits = 0, fmt = 0, pos = 12, dataAt = -1, dataLen = 0;
            while (pos + 8 <= b.Length)
            {
                string id = Encoding.ASCII.GetString(b, pos, 4); int len = BitConverter.ToInt32(b, pos + 4);
                if (id == "fmt ") { fmt = (ushort)BitConverter.ToInt16(b, pos + 8); ch = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); bits = BitConverter.ToInt16(b, pos + 22); }
                else if (id == "data") { dataAt = pos + 8; dataLen = Math.Min(len, b.Length - dataAt); break; }
                if (len < 0) return null;
                pos += 8 + len + (len & 1);
            }
            if (dataAt < 0 || (fmt != 1 && fmt != 0xFFFE) || bits != 16 || ch < 1 || rate <= 0) return null;
            int frames = dataLen / (2 * ch); if (frames <= 0) return null;
            var d = new float[frames]; float peak = 0.001f;
            for (int i = 0; i < frames; i++)
            {
                float v = 0; for (int c = 0; c < ch; c++) v += BitConverter.ToInt16(b, dataAt + (i * ch + c) * 2) / 32768f;
                v /= ch; d[i] = v; if (Mathf.Abs(v) > peak) peak = Mathf.Abs(v);
            }
            float g = 0.9f / peak; for (int i = 0; i < frames; i++) d[i] *= g;
            var clip = AudioClip.Create(Path.GetFileNameWithoutExtension(path), frames, 1, rate, false); clip.SetData(d, 0); return clip;
        }
        readonly float[] nextByKind = new float[6];
        AudioSource[] pool; int poolIdx;
        void PlaySounds()
        {
            Z.Snd[] q; lock (Z.Sounds) { q = Z.Sounds.ToArray(); Z.Sounds.Clear(); }
            if (q.Length == 0 || !Settings.I.Sound) return;
            if (src == null) InitAudio();
            if (pool == null) { pool = new AudioSource[6]; for (int i = 0; i < pool.Length; i++) { pool[i] = src.gameObject.AddComponent<AudioSource>(); pool[i].spatialBlend = 0f; pool[i].playOnAwake = false; } }
            var cam = Camera.main; var cc = ToolsModifierControl.cameraController; if (cam == null) return;
            // 0.7.1：距离从「镜头看着的地面点」算（不是半空中的镜头本身），可听半径跟着缩放走：拉近看一条街，就只听这条街
            Vector3 focus = cc != null ? cc.m_currentPosition : cam.transform.position;
            float zoom = cc != null ? cc.m_currentSize : 500f;
            float radius = Mathf.Clamp(zoom * Settings.I.SoundZoom, 40f, Settings.I.SoundDistance);
            bool[] played = new bool[6];
            foreach (var e in q)
            {
                if (played[e.Kind]) continue;   // 同一帧同类只响一次
                Vector3 dv = e.Pos - focus; dv.y = 0; float d = dv.magnitude;
                if (d > radius) continue;
                Vector3 sp = cam.WorldToScreenPoint(e.Pos);
                bool onScreen = sp.z > 0 && sp.x >= 0 && sp.x <= Screen.width && sp.y >= 0 && sp.y <= Screen.height;
                if (Settings.I.SoundOnScreen && !onScreen) continue;
                if (Time.realtimeSinceStartup < nextByKind[e.Kind]) continue;
                float k = 1f - d / radius; float vol = Settings.I.Volume * k * k;   // 平方衰减，到边上就听不见
                if (vol < 0.02f) continue;
                var a = pool[poolIdx++ % pool.Length];
                a.panStereo = sp.z > 0 ? Mathf.Clamp((sp.x / Screen.width - 0.5f) * 1.6f, -0.8f, 0.8f) : 0f;   // 屏幕左边的声音从左声道出
                AudioClip clip = e.Kind == 5 ? (shouts != null && shouts.Length > 0 ? shouts[UnityEngine.Random.Range(0, shouts.Length)] : clips[0]) : clips[e.Kind];
                a.pitch = e.Kind == 5 ? UnityEngine.Random.Range(0.9f, 1.12f) : 1f;   // 惊呼每次音高略不同，听起来不像同一个人
                a.PlayOneShot(clip, vol); played[e.Kind] = true;
                nextByKind[e.Kind] = Time.realtimeSinceStartup + (e.Kind == 1 || e.Kind == 4 ? 0.2f : e.Kind == 2 ? 1f : e.Kind == 5 ? Settings.I.FleeShoutGap : Settings.I.ScreamGap);
            }
        }

        readonly List<UILabel> bubbles = new List<UILabel>();
        void UpdateBubbles(Camera cam, UIView view, float ratio, Vector3 camPos)
        {
            int n = 0;
            if (Settings.I.Bubbles && Z.Loaded)
            {
                uint now = Singleton<SimulationManager>.instance.m_currentFrameIndex;
                Z.Bub[] bs; lock (Z.Bubbles) bs = Z.Bubbles.ToArray();
                var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
                foreach (var b in bs)
                {
                    if (now > b.Until || (insts[b.Inst].m_flags & CitizenInstance.Flags.Created) == 0 || insts[b.Inst].m_citizen != b.Cit) continue;
                    Vector3 w = insts[b.Inst].GetSmoothPosition(b.Inst) + Vector3.up * 5f;
                    if ((w - camPos).sqrMagnitude > Settings.I.LabelDistance * Settings.I.LabelDistance) continue;
                    Vector3 sp = cam.WorldToScreenPoint(w);
                    if (sp.z <= 0 || sp.x < 0 || sp.x > Screen.width || sp.y < 0 || sp.y > Screen.height) continue;
                    UILabel l;
                    if (n < bubbles.Count) l = bubbles[n];
                    else
                    {
                        l = view.AddUIComponent(typeof(UILabel)) as UILabel;
                        l.backgroundSprite = "GenericPanelWhite"; l.padding = new RectOffset(7, 7, 4, 3); l.autoSize = true; l.textScale = 0.9f;
                        bubbles.Add(l);
                    }
                    n++;
                    l.text = b.Text; l.isVisible = true;
                    l.color = b.Kind == 0 ? new Color32(215, 230, 255, 235) : b.Kind == 2 ? new Color32(60, 60, 60, 235) : new Color32(255, 255, 255, 235);
                    l.textColor = b.Kind == 2 ? new Color32(255, 90, 90, 255) : new Color32(20, 20, 20, 255);
                    l.absolutePosition = new Vector3(sp.x * ratio - l.width / 2f, (Screen.height - sp.y) * ratio - l.height - 6f);
                }
            }
            for (int i = n; i < bubbles.Count; i++) if (bubbles[i].isVisible) bubbles[i].isVisible = false;
        }

        int tagErr, used;
        void Tag(Vector3 world, string text, Color col, Camera cam, UIView view, float ratio, Vector3 camPos)
        {
            if (used >= (int)Settings.I.LabelMax) return;
            Vector3 sp0 = cam.WorldToScreenPoint(world);
            foreach (var prev in shown) if (prev.Key == text && (prev.Value - sp0).sqrMagnitude < 3600f) return;   // 同样的字挨得太近就不重复画
            shown.Add(new KeyValuePair<string, Vector3>(text, sp0));
            if ((world - camPos).sqrMagnitude > Settings.I.LabelDistance * Settings.I.LabelDistance) return;
            Vector3 sp = cam.WorldToScreenPoint(world);
            if (sp.z <= 0 || sp.x < 0 || sp.x > Screen.width || sp.y < 0 || sp.y > Screen.height) return;
            UILabel l;
            if (used < tags.Count) l = tags[used];
            else
            {
                l = view.AddUIComponent(typeof(UILabel)) as UILabel;
                l.textScale = 0.85f; l.backgroundSprite = "GenericPanel"; l.padding = new RectOffset(5, 5, 3, 2); l.autoSize = true;
                tags.Add(l);
            }
            used++;
            l.text = text; l.textColor = col; l.color = new Color32(20, 20, 20, 200); l.isVisible = true;
            l.absolutePosition = new Vector3(sp.x * ratio - l.width / 2f, (Screen.height - sp.y) * ratio - l.height);
        }

        readonly List<KeyValuePair<string, Vector3>> shown = new List<KeyValuePair<string, Vector3>>();
        void UpdateTags()
        {
            used = 0; shown.Clear();
            var cam = Camera.main; var view = UIView.GetAView();
            if (Settings.I.ShowLabels && cam != null && view != null && Z.Loaded)
            {
                float ratio = view.fixedHeight / (float)Screen.height; Vector3 camPos = cam.transform.position;
                var insts = Singleton<CitizenManager>.instance.m_instances.m_buffer;
                var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
                foreach (var p in Z.GrabList()) Tag(insts[p].GetSmoothPosition(p) + Vector3.up * 4f, "被丧尸抓住！", new Color(1f, 0.6f, 0.2f), cam, view, ratio, camPos);
                foreach (var b in Z.SiegedBuildings) Tag(bs[b].m_position + Vector3.up * 25f, "丧尸围攻中", new Color(1f, 0.5f, 1f), cam, view, ratio, camPos);
                foreach (var b in Z.ReportedBuildings) Tag(bs[b].m_position + Vector3.up * 35f, "已报警·警车赶来", new Color(0.5f, 0.75f, 1f), cam, view, ratio, camPos);
                var vbuf = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
                ushort[] down; try { down = new List<ushort>(Z.CopDownUntil.Keys).ToArray(); } catch { down = new ushort[0]; }
                foreach (var v in down) Tag(vbuf[v].GetSmoothPosition(v) + Vector3.up * 6f, "警员被丧尸咬了！", new Color(1f, 0.3f, 0.3f), cam, view, ratio, camPos);
                if (Settings.I.LabelOfficers) foreach (var of in Z.OfficerList()) Tag(insts[of].GetSmoothPosition(of) + Vector3.up * 3f, "警员", new Color(0.55f, 0.75f, 1f), cam, view, ratio, camPos);
                    foreach (var c in Z.CorpseList()) Tag(insts[c].GetSmoothPosition(c) + Vector3.up * 3f, "死亡", new Color(1f, 0.3f, 0.3f), cam, view, ratio, camPos);
                    }
            for (int i = used; i < tags.Count; i++) if (tags[i].isVisible) tags[i].isVisible = false;
            if (cam != null && view != null) UpdateBubbles(cam, view, view.fixedHeight / (float)Screen.height, cam.transform.position);
        }
    }
}
