using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public interface IShowcaseCadSession
{
    Task<string> RunAsync(CancellationToken cancellation, Action<string> report);
    Task<string> RunProfileAsync(CancellationToken cancellation, Action<int, string> report);
    Task<string> RunProjectAsync(ShowcaseProjectKind project, ShowcaseRunMode mode,
        CancellationToken cancellation, Action<int, int, string> report);
    Task<string> RunFeatureAsync(string featureKey, string command, string title,
        CancellationToken cancellation, Action<string> report);
    void BeginResultView(Action returnToDemo);
    void EndResultView();
    void Reset();
    void Close();
}

public partial class ShowcaseWindow : Window
{
    private const string Automatic = "STANDARD · 오수관로 종단 검토";
    private const string Synthetic = "단일 · 합성 SWMM 관망";
    private const string Featured = "추천 시연";
    private static readonly string[] Projects =
        { Automatic, "제주 상수도", "부산 하수도", "국내 GIS", Synthetic };
    private static readonly string[] Modes = { "STANDARD", "VALIDATION" };

    private static readonly IReadOnlyDictionary<string, string> CatalogDescriptions =
        FeatureCatalog.Ordered
            .GroupBy(f => f.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Description, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> Categories = new Dictionary<string, string>
    {
        ["M-HYD"] = "관망·수리", ["M-HYD-ADAPTER"] = "관망·수리",
        ["M-PROFILE"] = "종단·횡단", ["M-ALIGN"] = "측량·지형·토공",
        ["M-TERRAIN"] = "측량·지형·토공", ["M-SPATIAL"] = "GIS", ["M-COORD"] = "GIS",
        ["M-PROVIDER"] = "GIS·온라인 연계", ["M-CAD"] = "CAD 공통",
        ["M-TABLE"] = "표·Excel", ["M-EXCHANGE"] = "데이터 교환", ["M-FILE"] = "파일"
    };

    private sealed record Row(SearchHit Hit, ImageSource? Icon, string Status, string Category)
    {
        public string Description => CatalogDescriptions.TryGetValue(Hit.Key, out var desc) ? desc : "";
    }

    private readonly Action<string> _openProductCommand;
    private readonly IShowcaseCadSession? _session;
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.Ordinal);
    private CancellationTokenSource? _running;
    private bool _ready;

    public ShowcaseWindow(Action<string> openProductCommand, IShowcaseCadSession? session = null)
    {
        _openProductCommand = openProductCommand ?? throw new ArgumentNullException(nameof(openProductCommand));
        _session = session;
        InitializeComponent();
        HostTheme.Apply(this, dark: true);
        ProjectBox.ItemsSource = Projects;
        ProjectBox.SelectedIndex = 0;
        ModeBox.ItemsSource = Modes;
        ModeBox.SelectedIndex = 0;
        CategoryBox.ItemsSource = new[] { Featured, "전체" }.Concat(Categories.Values.Distinct()).Concat(new[] { "기타" }).ToArray();
        CategoryBox.SelectedIndex = 0;
        _ready = true;
        Refresh(this, new RoutedEventArgs());
        Status.Text = "대기";
        Loaded += (_, __) =>
        {
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            QueryBox.Focus();
        };
    }

    private ShowcaseProjectKind SelectedProject => ProjectBox.SelectedIndex switch
    {
        1 => ShowcaseProjectKind.JejuWater,
        2 => ShowcaseProjectKind.BusanSewer,
        3 => ShowcaseProjectKind.KoreaGis,
        4 => ShowcaseProjectKind.SyntheticNextPipe,
        _ => ShowcaseProjectKind.StandardProfile
    };

    private ShowcaseRunMode SelectedMode => ModeBox.SelectedIndex == 1
        ? ShowcaseRunMode.Validation : ShowcaseRunMode.Standard;

    private bool IsProfile => SelectedProject is ShowcaseProjectKind.StandardProfile or ShowcaseProjectKind.BusanSewer;

    private string? BlockReason => _session == null ? "자동 시연은 ZWCAD에서 실행하세요." : null;

    private void Refresh(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var query = QueryBox.Text.Trim();
        var category = CategoryBox.SelectedItem as string;
        bool categoryQuery = Categories.Values.Contains(query) || query == "기타";
        var rows = new List<Row>();
        foreach (var hit in FeatureSearch.Query(categoryQuery ? "" : query, limit: 0))
        {
            var module = FeaturePages.Find(hit.Key)?.Module ?? "";
            string group = Categories.TryGetValue(module, out var label) ? label : "기타";
            if (category == Featured)
            {
                if (query.Length == 0 && (IsProfile ? Priority(hit.Key) > 3 : hit.Key != "nextpipe")) continue;
            }
            else if (category != "전체" && category != group) continue;
            if (categoryQuery && query != group) continue;
            if (!_icons.TryGetValue(hit.Key, out var icon))
            {
                icon = FeatureIcons.GetSmall(hit.Key, true) ?? FeatureIcons.GetSmall("generic", true);
                _icons.Add(hit.Key, icon);
            }
            string availability = module == "M-PROVIDER" ? "온라인 연결 필요"
                : hit.Key == "nextpipe" && BlockReason == null ? "단일 시연"
                : IsProfile && Priority(hit.Key) <= 2 ? $"종단 검토 {Priority(hit.Key) + 2}단계" : "";
            rows.Add(new Row(hit, icon, availability, group));
        }
        ResultList.ItemsSource = query.Length == 0 && IsProfile
            ? rows.OrderBy(row => Priority(row.Hit.Key)).ToArray() : rows.ToArray();
        ResultList.SelectedIndex = rows.Count == 0 ? -1 : 0;
        CountText.Text = rows.Count == 0 ? "검색 결과 없음" : $"결과 {rows.Count} / {FeatureCatalog.Ordered.Count}";
        ShowDetails(this, e);
    }

    private static int Priority(string key) => key switch
    {
        "bundle" => 0, "station" => 1, "diag" => 2, "nextpipe" => 3, _ => 4
    };

    private void ShowDetails(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var row = ResultList.SelectedItem as Row;
        string project = BlockReason ?? SelectedProject switch
        {
            ShowcaseProjectKind.JejuWater => "제주 상수도: NetinpMaker → EPANET 2.2 호환 배수지·펌프·GPV밸브 관망 작도",
            ShowcaseProjectKind.BusanSewer => "부산 하수도: 종단(V:H=10:1) + 각주공식 토공 + KDS 61 토피·맨홀간격 검토",
            ShowcaseProjectKind.KoreaGis => "국내 GIS: 오목 유역(X-슬랩) + 경사도(°) + 비정수 TIN 절성토 적분",
            ShowcaseProjectKind.SyntheticNextPipe => "단일 시연: 자체 합성 SWMM 관망 P → Q. 별도 도면에서 결과를 확인합니다.",
            _ => "가상 과업: 오수관로 종단 검토 및 인계 (V:H=10:1 + 띠표 + KDS 61)\n" + ShowcaseProfileScenario.Parameters,
        };
        Details.Text = row == null ? project : $"{project}\n{row.Hit.Title} · {row.Category}";
        if (row != null && row.Status.Length > 0) Details.Text += $" · {row.Status}";
        if (row != null && row.Description.Length > 0) Details.Text += "\n" + row.Description;
        RunButton.IsEnabled = _running == null && BlockReason == null;
        RunAllButton.IsEnabled = _running == null && BlockReason == null;
        RunSelectedButton.IsEnabled = _running == null && BlockReason == null && row != null && row.Category != "GIS·온라인 연계";
        OpenProductButton.IsEnabled = _running == null && row != null && row.Category != "GIS·온라인 연계";
    }

    private async void Run(object sender, RoutedEventArgs e) => await RunScenario(SelectedProject);

    private async void RunAll(object sender, RoutedEventArgs e) => await RunAllProjectsAsync();

    private async void RunSelected(object sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is not Row row || row.Category == "GIS·온라인 연계") return;
        if (row.Hit.Key == "nextpipe")
            await RunScenario(ShowcaseProjectKind.SyntheticNextPipe);
        else
            await RunSingleFeatureAsync(row.Hit.Key, row.Hit.Command, row.Hit.Title);
    }

    private void OpenProduct(object sender, RoutedEventArgs e)
    {
        if (_running != null || ResultList.SelectedItem is not Row row || row.Category == "GIS·온라인 연계")
            return;
        Status.Text = "제품 기능 열기 요청";
        _openProductCommand(row.Hit.Command);
    }

    private async Task RunScenario(ShowcaseProjectKind project)
    {
        if (_running != null || BlockReason != null || _session == null) return;
        using var source = new CancellationTokenSource();
        _running = source;
        SetBusy(true);
        Log.Text = "";
        int completed = 0, total = 1;
        void Append(string message)
        {
            Log.Text += message + Environment.NewLine;
            CurrentStep.Text = message;
        }
        CurrentStep.Text = "";
        Status.Text = $"실행 중 · {SelectedMode}";
        bool showResult = false;
        try
        {
            string readback = await _session.RunProjectAsync(project, SelectedMode, source.Token, (step, maxSteps, message) =>
            {
                completed = step;
                total = Math.Max(maxSteps, 1);
                Append(message);
                Status.Text = $"실행 중 · {completed}/{total}";
            });
            Status.Text = $"결과 확인 · {total}/{total} · {readback}";
            showResult = true;
        }
        catch (OperationCanceledException) { Status.Text = $"중지 · {completed}/{total}"; }
        catch (Exception ex) { Status.Text = $"실패 · {completed}/{total} · {ex.Message}"; }
        finally
        {
            _running = null;
            SetBusy(false);
        }
        if (showResult)
        {
            try
            {
                _session.BeginResultView(ShowDemo);
                Hide();
            }
            catch (Exception ex)
            {
                ShowDemo();
                CurrentStep.Text = "CAD 결과 전환 실패 · " + ex.Message;
            }
        }
    }

    private async Task RunAllProjectsAsync()
    {
        if (_running != null || BlockReason != null || _session == null) return;
        using var source = new CancellationTokenSource();
        _running = source;
        SetBusy(true);
        Log.Text = "";
        var targets = new[] { ShowcaseProjectKind.JejuWater, ShowcaseProjectKind.BusanSewer, ShowcaseProjectKind.KoreaGis };
        var summaries = new List<string>();
        int done = 0;
        try
        {
            foreach (var p in targets)
            {
                source.Token.ThrowIfCancellationRequested();
                string res = await _session.RunProjectAsync(p, SelectedMode, source.Token, (_, __, msg) =>
                {
                    Log.Text += $"[{p}] {msg}{Environment.NewLine}";
                    CurrentStep.Text = $"[{p}] {msg}";
                });
                summaries.Add($"{p}: {res}");
                done++;
                Status.Text = $"3대 프로젝트 진행 중 · {done}/{targets.Length}";
            }
            Status.Text = $"3대 프로젝트 전체 완료 ({done}/{targets.Length}) · {string.Join(" | ", summaries)}";
        }
        catch (OperationCanceledException) { Status.Text = $"중지 · {done}/{targets.Length}"; }
        catch (Exception ex) { Status.Text = $"실패 · {done}/{targets.Length} · {ex.Message}"; }
        finally
        {
            _running = null;
            SetBusy(false);
        }
    }

    private async Task RunSingleFeatureAsync(string key, string command, string title)
    {
        if (_running != null || BlockReason != null || _session == null) return;
        using var source = new CancellationTokenSource();
        _running = source;
        SetBusy(true);
        Log.Text = "";
        CurrentStep.Text = "";
        Status.Text = $"실행 중 · {command}";
        bool showResult = false;
        try
        {
            string readback = await _session.RunFeatureAsync(key, command, title, source.Token, msg =>
            {
                Log.Text += msg + Environment.NewLine;
                CurrentStep.Text = msg;
            });
            Status.Text = $"결과 확인 · {command} · {readback}";
            showResult = true;
        }
        catch (OperationCanceledException) { Status.Text = $"중지 · {command}"; }
        catch (Exception ex) { Status.Text = $"실패 · {command} · {ex.Message}"; }
        finally
        {
            _running = null;
            SetBusy(false);
        }
        if (showResult)
        {
            try { _session.BeginResultView(ShowDemo); Hide(); }
            catch (Exception ex) { ShowDemo(); CurrentStep.Text = "CAD 결과 전환 실패 · " + ex.Message; }
        }
    }

    public void ShowDemo()
    {
        _session?.EndResultView();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        QueryBox.Focus();
    }

    private void SetBusy(bool busy)
    {
        StopButton.IsEnabled = busy;
        ResetButton.IsEnabled = !busy;
        ProjectBox.IsEnabled = !busy;
        ModeBox.IsEnabled = !busy;
        ShowDetails(this, new RoutedEventArgs());
    }

    private void Stop(object sender, RoutedEventArgs e)
    {
        var running = _running;
        if (running == null) return;
        Status.Text = "중지 요청 · 작업 단계 종료 및 복구 대기";
        running.Cancel();
    }

    private void Reset(object sender, RoutedEventArgs e)
    {
        if (_running != null) return;
        try
        {
            _session?.Reset();
            Status.Text = "대기";
            Log.Text = "";
            CurrentStep.Text = "";
        }
        catch (Exception ex) { Status.Text = "복구 실패 · " + ex.Message; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running != null)
        {
            e.Cancel = true;
            Status.Text = "중지 요청 · 복구 후 창을 닫을 수 있습니다.";
            _running.Cancel();
        }
        else
        {
            try { _session?.Close(); }
            catch (Exception ex) { e.Cancel = true; Status.Text = "복구 실패 · " + ex.Message; }
        }
        base.OnClosing(e);
        if (!e.Cancel) _session?.EndResultView();
    }

    private void CloseDemo(object sender, RoutedEventArgs e) => Close();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !ProjectBox.IsDropDownOpen && !CategoryBox.IsDropDownOpen)
        {
            e.Handled = true;
            Close();
        }
        else if (QueryBox.IsKeyboardFocusWithin && (e.Key == Key.Up || e.Key == Key.Down) && ResultList.Items.Count > 0)
        {
            ResultList.SelectedIndex = Math.Max(0, Math.Min(ResultList.Items.Count - 1,
                ResultList.SelectedIndex + (e.Key == Key.Up ? -1 : 1)));
            ResultList.ScrollIntoView(ResultList.SelectedItem);
            e.Handled = true;
        }
    }
}
