using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;

public static class ProvenanceLabels
{
    private static readonly Dictionary<string, string> KeyLabels = new(StringComparer.Ordinal)
    {
        ["source"] = "원본",
        ["other"] = "비교 대상",
        ["target"] = "대상",
        ["scope"] = "범위",
        ["mode"] = "방식",
        ["markers"] = "표식 수",
        ["context"] = "문맥",
        ["plane_residual"] = "평면 잔차",
        ["residual"] = "잔차",
        ["model"] = "모델",
        ["node_uuid"] = "노드 UUID",
        ["external_id_raw"] = "외부 ID 원본",
        ["normalized"] = "정규화",
        ["kind"] = "종류",
        ["position"] = "위치",
        ["total_head"] = "전수두",
        ["head_role"] = "수두 역할",
        ["datum"] = "기준면",
        ["pattern"] = "패턴",
        ["clock"] = "패턴 시계",
        ["engine_profile"] = "엔진 프로파일",
        ["draft_status"] = "초안 상태",
        ["missing_fields"] = "누락 항목",
        ["occurrence"] = "배치 위치",
        ["commit_state"] = "저장 상태",
        ["frame"] = "도면 영역",
        ["plane"] = "평면",
        ["blank_policy"] = "빈칸 정책",
        ["flip"] = "방향 반전",
        ["length"] = "길이",
        ["excel_binding"] = "엑셀 연결",
        ["requested"] = "요청 버전",
        ["revision"] = "리비전",
        ["manifest"] = "매니페스트",
    };

    private static readonly Dictionary<string, string> ValueLabels = new(StringComparer.Ordinal)
    {
        ["NULL"] = "없음",
        ["NONE"] = "없음",
        ["TRUE"] = "예",
        ["FALSE"] = "아니요",
    };

        public static string ToKorean(string? provenance)
    {
        if (string.IsNullOrEmpty(provenance))
        {
            return string.Empty;
        }

        string[] lines = provenance!.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(ConvertLine(lines[i]));
        }

        return sb.ToString();
    }

    private static string ConvertLine(string line)
    {
        if (line.Length == 0)
        {
            return line;
        }

        string[] tokens = line.Split(' ');
        var parts = new List<string>(tokens.Length);
        foreach (string token in tokens)
        {
            parts.Add(ConvertToken(token));
        }

        return string.Join(" ", parts);
    }

    private static string ConvertToken(string token)
    {
        int eq = token.IndexOf('=');
        if (eq <= 0)
        {
            return token;
        }

        string key = token.Substring(0, eq);
        if (!KeyLabels.TryGetValue(key, out string? label))
        {
            return token;
        }

        string value = token.Substring(eq + 1);
        string shown = ValueLabels.TryGetValue(value, out string? valueLabel) ? valueLabel : value;
        return label + ": " + shown;
    }
}
