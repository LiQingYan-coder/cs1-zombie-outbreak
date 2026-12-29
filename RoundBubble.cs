// 【折叠成小圆圈】（2026-12-29 用户：「平时不用的时候折叠成一个小圆圈……不要折叠的时候显示成一个横框，横框毕竟还是占地」）
// 本文件由 scripts\templates\RoundBubble.cs.tpl 生成，各自制 mod 各放一份（每个 mod 独立仓库），改模板后重新拷贝，别单独改。
// 做法：面板折叠时整个面板 isVisible=false（UIComponent.isVisible 不会 SetActive，面板 Update 照跑，飘字/统计不受影响，
//   ColossalManaged set_isVisible 的 IL 核过），屏幕上只剩一个 40 像素的圆按钮（原版图集 RoundBackBig，和主工具栏圆按钮同一套），
//   中间一个字。点一下 = 展开；按住拖动 = 挪位置。圆圈位置单独存 %LOCALAPPDATA%\Colossal Order\Cities_Skylines\<key>_bubble.txt，
//   第一次折叠时放在面板右上角（折叠按钮那里）。悬停提示里有 mod 名和一行摘要。
using System;
using System.IO;
using ColossalFramework.IO;
using ColossalFramework.UI;
using UnityEngine;

namespace ZombieOutbreak
{
    public class RoundBubble : UIPanel
    {
        public const float D = 40f;
        UILabel glyph; UIDragHandle drag; Vector3 downMouse; string key, title, summary = ""; Action expand; bool placed;

        public static RoundBubble Create(string key, string glyphText, string title, Action expand)
        {
            var b = (RoundBubble)UIView.GetAView().AddUIComponent(typeof(RoundBubble));
            b.key = key; b.title = title; b.expand = expand;
            b.size = new Vector2(D, D); b.isVisible = false;
            b.backgroundSprite = Has(b, "RoundBackBig") ? "RoundBackBig" : "GenericPanel";
            b.glyph = b.AddUIComponent<UILabel>(); b.glyph.isInteractive = false; b.glyph.text = glyphText; b.glyph.textScale = 1.1f;
            b.glyph.autoSize = false; b.glyph.size = new Vector2(D, D); b.glyph.relativePosition = Vector3.zero;
            b.glyph.textAlignment = UIHorizontalAlignment.Center; b.glyph.verticalAlignment = UIVerticalAlignment.Middle; b.glyph.padding = new RectOffset(0, 0, 4, 0);
            b.drag = b.AddUIComponent<UIDragHandle>(); b.drag.size = new Vector2(D, D); b.drag.relativePosition = Vector3.zero; b.drag.target = b;
            b.drag.eventMouseDown += (c, p) => { b.downMouse = Input.mousePosition; };
            b.drag.eventMouseUp += (c, p) =>
            {
                if ((Input.mousePosition - b.downMouse).sqrMagnitude < 36f) { try { b.expand?.Invoke(); } catch (Exception e) { Debug.LogWarning("[" + b.key + "] 圆圈展开失败: " + e.Message); } return; }
                b.Clamp(); b.Save();
            };
            b.drag.eventMouseEnter += (c, p) => { if (Has(b, "RoundBackBigHovered")) b.backgroundSprite = "RoundBackBigHovered"; };
            b.drag.eventMouseLeave += (c, p) => { if (Has(b, "RoundBackBig")) b.backgroundSprite = "RoundBackBig"; };
            b.placed = b.Load();
            b.Tip();
            return b;
        }

        static bool Has(UIPanel c, string sprite) { try { return c.atlas != null && c.atlas[sprite] != null; } catch { return false; } }

        // 面板折叠/展开时调：col=true 显示圆圈、藏面板；第一次显示时放在面板右上角
        public void Apply(UIPanel panel, bool col)
        {
            if (col && !placed && panel != null) { relativePosition = new Vector3(panel.relativePosition.x + panel.width - D - 4f, panel.relativePosition.y + 2f); placed = true; Clamp(); Save(); }
            if (col) Clamp();
            isVisible = col;
            if (panel != null) panel.isVisible = !col;
            if (col) BringToFront();
        }

        public void SetSummary(string s) { if (s == null) s = ""; if (s == summary) return; summary = s; Tip(); }
        void Tip() { if (drag != null) drag.tooltip = title + "\n点一下展开，按住拖动" + (summary.Length > 0 ? "\n" + summary : ""); }

        public void ResetPos() { placed = false; try { File.Delete(PathOf()); } catch { } }

        void Clamp()
        {
            var v = GetUIView(); if (v == null) return; var res = v.GetScreenResolution();
            relativePosition = new Vector3(Mathf.Clamp(relativePosition.x, 0, Mathf.Max(0, res.x - D)), Mathf.Clamp(relativePosition.y, 0, Mathf.Max(0, res.y - D)));
        }
        string PathOf() => Path.Combine(DataLocation.localApplicationData, key + "_bubble.txt");
        void Save() { try { File.WriteAllText(PathOf(), relativePosition.x.ToString("0") + "," + relativePosition.y.ToString("0")); } catch (Exception e) { Debug.LogWarning("[" + key + "] 圆圈位置保存失败: " + e.Message); } }
        bool Load()
        {
            try
            {
                var p = PathOf(); if (!File.Exists(p)) return false;
                var a = File.ReadAllText(p).Split(','); float x, y;
                if (a.Length == 2 && float.TryParse(a[0], out x) && float.TryParse(a[1], out y)) { relativePosition = new Vector3(x, y); return true; }
            }
            catch (Exception e) { Debug.LogWarning("[" + key + "] 圆圈位置读取失败: " + e.Message); }
            return false;
        }
    }
}
