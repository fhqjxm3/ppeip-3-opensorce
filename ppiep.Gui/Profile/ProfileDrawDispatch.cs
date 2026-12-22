using ppiep.Core;

namespace ppiep.Gui;

public sealed record SglDrawDispatchRequest(
    ProfileSheetData ActiveSheet,
    double HScale,
    double VScale,
    bool Use14BandAutoDesign,
    LongitudinalAutoDesignResult? AutoDesignResult,
    SheetPaperSize PaperSize,
    bool ExportReportRequested,
    string ExportReportPath,
    PlanPipeService LinkedService,
    int LinkedDiameterMm,
    string LinkedPipeMaterial,
    double FrostDepthM = 0.60,
    IReadOnlyList<CrossingUtilityInput>? Crossings = null);

public sealed record SglDrawResult(
    bool Cancelled,
    int Segments,
    int Circles,
    int Labels,
    int SyncedPipes,
    string? ExportedPath,
    string? Error);

public sealed record XscDrawDispatchRequest(
    ProfileSheetData ActiveSheet,
    string RouteId,
    EngineeringCrossSectionResult? EngineeringPlan,
    string? ApprovedExportPath,
    int LinkedDiameterMm,
    string LinkedPipeMaterial);

public sealed record XscDrawResult(
    bool Cancelled,
    int StationCount,
    int Segments,
    int Circles,
    int Labels,
    int SyncedPipes,
    string? ExportedPath,
    string? Error);
