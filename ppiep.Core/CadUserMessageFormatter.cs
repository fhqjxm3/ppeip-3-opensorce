using System;
using System.IO;

namespace ppiep.Core;

public static class CadUserMessageFormatter
{
    public static string FormatError(string featureName, Exception? ex)
    {
        string name = string.IsNullOrWhiteSpace(featureName) ? "빠이프" : featureName.Trim();
        if (ex is OperationCanceledException)
            return $"\n[{name}] 작업이 취소되었습니다. 도면은 변경되지 않았습니다.";

        string msg = ex?.Message?.Trim() ?? "알 수 없는 오류";
        return ex switch
        {
            FileNotFoundException or DirectoryNotFoundException =>
                $"\n[{name}] 파일을 찾을 수 없습니다: {msg} — 파일 경로와 이름을 확인한 뒤 다시 선택해 주세요.",
            IOException =>
                $"\n[{name}] 파일에 접근할 수 없습니다: {msg} — Excel 등 다른 프로그램에서 파일이 열려 있다면 닫고 다시 시도해 주세요.",
            UnauthorizedAccessException =>
                $"\n[{name}] 저장 권한이 없습니다: {msg} — 내 문서(Documents\\ppiep) 등 쓰기 가능한 폴더를 선택해 주세요.",
            FormatException or ArgumentException =>
                $"\n[{name}] 입력 형식을 확인해 주세요: {msg} — 수치·열 이름·필수 항목을 확인한 뒤 다시 실행해 주세요.",
            _ =>
                $"\n[{name}] 처리 중 오류가 발생했습니다: {msg} — 선택 객체와 설정값을 확인한 뒤 다시 실행해 주세요.",
        };
    }

    public static string FormatCancelled(string featureName)
    {
        string name = string.IsNullOrWhiteSpace(featureName) ? "빠이프" : featureName.Trim();
        return $"\n[{name}] 취소되었습니다 (도면 변경 없음).";
    }

    public static string FormatRejected(string featureName, string? guidance = null)
    {
        string name = string.IsNullOrWhiteSpace(featureName) ? "빠이프" : featureName.Trim();
        string tip = string.IsNullOrWhiteSpace(guidance)
            ? "선택 객체와 입력 조건을 확인한 뒤 다시 실행해 주세요."
            : guidance!.Trim();
        return $"\n[{name}] 실행 조건이 충족되지 않아 도면을 변경하지 않았습니다 — {tip}";
    }
}
