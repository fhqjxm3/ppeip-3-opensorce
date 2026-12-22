using System;
using System.Windows;
using ppiep.Core;

namespace ppiep.Gui;

public partial class LicenseWindow : Window
{
    private readonly string _storePath;
    private readonly LicenseGate _gate = new LicenseGate();

        public bool IsActivated { get; private set; }

    public LicenseWindow(string storePath)
    {
        InitializeComponent();
        _storePath = storePath;
        try
        {
            RefreshStatus();
        }
        catch (Exception ex)
        {
            ErrorText.Text = "상태 조회 실패: " + ex.Message;
        }
    }

    private void RefreshStatus()
    {
        string machine = MachineId.Current();
        var ent = new EntitlementGate().Evaluate(
            _storePath, LicensePaths.DefaultTrialPaths, machine, DateTimeOffset.UtcNow);
        IsActivated = ent.Kind == EntitlementKind.Licensed;

        SumStatus.Text = "상태: " + (ent.Kind switch
        {
            EntitlementKind.Licensed => "정품 라이선스",
            EntitlementKind.Trial => $"체험판 ({ent.Trial!.DaysLeft}일 남음)",
            _ => "미활성",
        });

        if (ent.Trial != null)
        {
            SumTrial.Text = ent.Trial.State switch
            {
                TrialState.Active => "체험판 만료: " + ent.Trial.ExpiresUtc.UtcDateTime.ToString("yyyy-MM-dd") + " (첫 사용부터 30일)",
                TrialState.Expired => "체험판 만료됨(" + ent.Trial.ExpiresUtc.UtcDateTime.ToString("yyyy-MM-dd") + ") — 라이선스 키를 활성화하면 계속 사용할 수 있습니다.",
                _ => "체험판 기록 무결성 오류 — 라이선스 키를 활성화하거나 지원에 문의하세요.",
            };
        }
        else SumTrial.Text = "";

        var info = ent.License;
        if (ent.Kind == EntitlementKind.Licensed && info != null)
        {
            SumLicensee.Text = "사용자: " + info.Licensee;
            SumKey.Text = "키 ID: " + info.KeyId;
            SumExpires.Text = (info.ExpiresUtc.HasValue
                ? "만료: " + info.ExpiresUtc.Value.UtcDateTime.ToString("yyyy-MM-dd")
                : "만료: 영구") + (string.IsNullOrEmpty(info.Machine) ? "" : " · 이 컴퓨터에 바인딩됨");
        }
        else
        {
            var status = _gate.Check(_storePath, DateTimeOffset.UtcNow, machine, out var bad);
            SumLicensee.Text = status == LicenseStatus.Malformed ? "" : "저장된 키: " + StatusText(status);
            SumKey.Text = bad != null ? "키 ID: " + bad.KeyId : "";
            SumExpires.Text = "";
        }

        SumMachine.Text = "머신 지문(노드락 키 발급 시 전달): " + machine;
    }

    private void Activate_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        try
        {
            var status = _gate.Activate(KeyText.Text, _storePath, DateTimeOffset.UtcNow, MachineId.Current(), out _);
            if (status == LicenseStatus.Valid)
            {
                KeyText.Text = "";
                RefreshStatus();
                MessageBox.Show(this, "라이선스가 활성화되었습니다.", "빠이프",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                IsActivated = false;
                ErrorText.Text = "활성화 실패: " + StatusText(status);
            }
        }
        catch (Exception ex)
        {
            IsActivated = false;
            ErrorText.Text = "활성화 저장 실패: " + ex.Message;
            MessageBox.Show(this, ex.Message, "빠이프 — 저장 오류",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static string StatusText(LicenseStatus s)
    {
        switch (s)
        {
            case LicenseStatus.Valid: return "유효";
            case LicenseStatus.Malformed: return "형식 오류 또는 미활성";
            case LicenseStatus.BadSignature: return "서명 불일치(위조 의심)";
            case LicenseStatus.WrongProduct: return "제품 불일치";
            case LicenseStatus.WrongMachine: return "머신 불일치(다른 컴퓨터에 바인딩된 키)";
            case LicenseStatus.Expired: return "만료됨";
            default: return s.ToString();
        }
    }
}
