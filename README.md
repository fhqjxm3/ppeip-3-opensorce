![PPiep](media/brand/og-image.png)

# PPiep (빠이프) — ZWCAD 리본 소스코드

상하수도·관로 설계용 ZWCAD 2026 애드인 v3.0.87의 리본 6개 패널과 공용 코어 소스, 주요 화면 이미지·영상입니다.

## 리본 화면

![PPiep 리본](media/figures/ribbon_main.webp)

![기능 검색 창](media/figures/search_window.webp)

## 주요 기능 데모

| 기능 | 미리보기 | 원본 영상 |
|---|---|---|
| 단일 종단 | <img src="media/demos/single-profile.gif" alt="단일 종단" width="320"> | [MP4](media/demos/single-profile.mp4) |
| 관로 횡단 | <img src="media/demos/pipe-cross.gif" alt="관로 횡단" width="320"> | [MP4](media/demos/pipe-cross.mp4) |
| 평면 관로 | <img src="media/demos/planpipe-preview.gif" alt="평면 관로" width="320"> | [MP4](media/demos/planpipe-preview.mp4) |
| 평면 관로 물량·라벨 | <img src="media/demos/planpipe-qty.gif" alt="평면 관로 물량·라벨" width="320"> | [MP4](media/demos/planpipe-qty.mp4) |
| 토적표 | <img src="media/demos/earthwork-table.gif" alt="토적표" width="320"> | [MP4](media/demos/earthwork-table.mp4) |
| 수량표 | <img src="media/demos/qty-table-poster.webp" alt="수량표" width="320"> | [MP4](media/demos/qty-table.mp4) |
| 단면 규격 라이브러리 | <img src="media/demos/cross-library.gif" alt="단면 규격 라이브러리" width="320"> | [MP4](media/demos/cross-library.mp4) |
| 관망 진단 | <img src="media/demos/diag.gif" alt="관망 진단" width="320"> | [MP4](media/demos/diag.mp4) |
| 수리 해석 | <img src="media/demos/hydraulic-autoread.gif" alt="수리 해석" width="320"> | [MP4](media/demos/hydraulic-autoread.mp4) |
| GIS 미니맵 | <img src="media/demos/gis-minimap.gif" alt="GIS 미니맵" width="320"> | [MP4](media/demos/gis-minimap.mp4) |
| 멀티 출력 | <img src="media/demos/multiplot-poster.webp" alt="멀티 출력" width="320"> | [MP4](media/demos/multiplot.mp4) |
| 독스탬프 | <img src="media/demos/docstamp.gif" alt="독스탬프" width="320"> | [MP4](media/demos/docstamp.mp4) |

## 리본 구성 (6개 패널 · 26개 명령)

| 패널 | 명령어 | ZWCAD 소스 경로 |
|---|---|---|
| PPiep | `PPIEP` | `ppiep.Cad.ZWCAD/PpiepSearchCommand.cs` |
| 종횡단·설계 | `PPSINGLEPROFILE`<br>`PPPIPECROSSSECTION`<br>`PPPIPEPLAN`<br>`PPLONGOBSTACLE`<br>`PPCROSSOBSTACLE`<br>`PPEARTHWORKTABLE`<br>`PPPROFILEFILE`<br>`PPCROSSFILE`<br>`PPCROSSPREVIEW` | `ppiep.Cad.ZWCAD/Profile/SglCommand.cs`<br>`ppiep.Cad.ZWCAD/Profile/XscCommand.cs`<br>`ppiep.Cad.ZWCAD/Profile/PlCommand.cs`<br>`ppiep.Cad.ZWCAD/Spatial/LsoCommand.cs`<br>`ppiep.Cad.ZWCAD/Spatial/XsoCommand.cs`<br>`ppiep.Cad.ZWCAD/TableExcel/EtCommand.cs`<br>`ppiep.Cad.ZWCAD/Profile/ProfileFileCommand.cs`<br>`ppiep.Cad.ZWCAD/Profile/CrossFileCommand.cs`<br>`ppiep.Cad.ZWCAD/Profile/CrossPreviewCommand.cs` |
| 관망·진단 | `PPDIAG`<br>`PPNEXTPIPE`<br>`PPXYZOOM`<br>`PPNUMBERFIND`<br>`PPLAYERFILTER` | `ppiep.Cad.ZWCAD/ProbeCommand.cs`<br>`ppiep.Cad.ZWCAD/Hydraulics/NextPipeCommand.cs`<br>`ppiep.Cad.ZWCAD/Coord/XyZoomCommand.cs`<br>`ppiep.Cad.ZWCAD/TableExcel/NumberFindCommand.cs`<br>`ppiep.Cad.ZWCAD/CadTools/LayerFilterCommand.cs` |
| 수리·GIS | `PPNETINPMAKER`<br>`PPSWMM52`<br>`PPCOORDTRANS`<br>`PPDWG2KML`<br>`PPSHPEXPORT` | `ppiep.Cad.ZWCAD/Hydraulics/NetinpMakerCommand.cs`<br>`ppiep.Cad.ZWCAD/Hydraulics/SwmmRunCommand.cs`<br>`ppiep.Cad.ZWCAD/Coord/CoordinateTransformCommand.cs`<br>`ppiep.Cad.ZWCAD/Exchange/Dwg2KmlCommand.cs`<br>`ppiep.Cad.ZWCAD/Exchange/ShpExportCommand.cs` |
| 표·도면산출 | `PPMULTIPLOT`<br>`PPEXCEL2TABLE`<br>`PPTABLE2EXCEL`<br>`PPBUNDLE`<br>`PPCLIPCOPY` | `ppiep.Cad.ZWCAD/PlotOutput/MultiPlotCommand.cs`<br>`ppiep.Cad.ZWCAD/TableExcel/E2tCommand.cs`<br>`ppiep.Cad.ZWCAD/TableExcel/Table2ExcelCommand.cs`<br>`ppiep.Cad.ZWCAD/ProbeCommand.cs`<br>`ppiep.Cad.ZWCAD/CadTools/ClipCopyCommand.cs` |
| 독스탬프 | `DCSP` | `ppiep.Cad.ZWCAD/DocStamp/DocStampCommand.cs` |

## 폴더 구조

- `ppiep.Cad.ZWCAD/` — ZWCAD 명령과 호스트 연결 코드
- `ppiep.Core/` — 설계 계산, 기능 목록, 공용 처리 코드
- `ppiep.Gui/` — 창, 팔레트, 리본 아이콘과 화면 요소
- `ppiep.Ppap/` — PPAP 입력·해석 결과 처리
- `vendor/engines/ppap/` — PPAP 실행 파일과 엔진 자료
- `media/` — 리본 화면, 기능 영상, 브랜드 이미지, 아이콘

## 빌드 환경

Windows와 .NET SDK가 필요합니다. ZWCAD 2026 SDK의 `ZwManaged.dll`, `ZwDatabaseMgd.dll`, `ZdWindows.dll`을 사용할 수 있으며, 로컬 SDK가 없으면 `ZWCAD.NetApi 20.26.0` 패키지를 참조합니다. 프로젝트 대상은 .NET Framework 4.8입니다.

```bash
dotnet build ppiep.Ribbon.sln -c Release
```

![jikgak](media/brand/jikgak_logo_full.png)

[jikgak.net](https://jikgak.net)
