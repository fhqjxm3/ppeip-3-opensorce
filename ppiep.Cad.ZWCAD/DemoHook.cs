using System;
using System.Collections.Generic;
using System.Globalization;
using ppiep.Core;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwGeo = ZwSoft.ZwCAD.Geometry;

namespace ppiep.Cad.ZWCAD;

public static class DemoHook
{
        private static ZwGeo.Point3d AnchorFor(string featureKey)
    {
        int h = 0;
        unchecked
        {
            foreach (char c in featureKey ?? string.Empty) h = h * 31 + c;
        }
        double dx = ((h & 0x7) - 3) * 8.0;
        double dy = (((h >> 3) & 0x7) - 3) * 6.0;
        return new ZwGeo.Point3d(dx, dy, 0);
    }

        public static void DrawApproved(string featureKey, string command, string title,
        (string Key, double Value)[] nums, ZwEd.Editor ed, double scale = 1.0)
    {
        try
        {
            var numbers = new Dictionary<string, double>(StringComparer.Ordinal);
            if (nums != null)
                foreach (var kv in nums) numbers[kv.Key] = kv.Value;

            string commandText = command ?? string.Empty;

            var texts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["cmd"] = commandText,
            };

            string receipt = DemoRenderer.Draw(featureKey, commandText, title, numbers, texts,
                AnchorFor(featureKey), scale);

            ed?.WriteMessage("\n[PPIEP-DRAW] " + OneLine(receipt));
        }
        catch (Exception ex)
        {
            try
            {
                ed?.WriteMessage("\n[PPIEP-DRAW] 도면 반영 실패(" + ex.GetType().Name + "): " + ex.Message +
                                 " — 계획은 유효하지만 도면은 변경되지 않았습니다.");
            }
            catch {  }
        }
    }

    private static string OneLine(string s)
        => string.IsNullOrEmpty(s) ? "NONE" : s.Replace("\r", " ").Replace("\n", " · ");
}