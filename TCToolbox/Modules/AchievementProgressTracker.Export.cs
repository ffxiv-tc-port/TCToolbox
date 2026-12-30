using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

// 本檔：把目前的瀏覽結果（篩選後的完整清單，不只畫面上那幾列）匯出成 CSV 或 JSON。
// 契約：內容在主執行緒抄成字串，寫檔在背景執行緒；不寫角色名或任何個人資料；不知道的進度留空，不寫 0。
public sealed unsafe partial class AchievementProgressTracker
{
    private const string ExportDirName = "AchievementExport";

    private FileDialogManager? fileDialog;
    private bool exportJson;
    private string exportStatus = string.Empty;
    private bool exportFailed;

    private sealed record ExportRow(
        uint Id,
        string Kind,
        string Category,
        string Name,
        string Description,
        int Points,
        string RewardItem,
        string RewardTitle,
        string Status,
        uint? ProgressCurrent,
        uint? ProgressMax,
        string? ProgressReadAt);

    private static string ExportDirectory() =>
        Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), ExportDirName);

    private void DrawExportControls()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("匯出：");
        ImGui.SameLine();
        if (ImGui.RadioButton("CSV", !exportJson)) exportJson = false;
        ImGui.SameLine();
        if (ImGui.RadioButton("JSON", exportJson)) exportJson = true;

        var empty = browseResults.Count == 0;
        if (empty) ImGui.BeginDisabled();

        ImGui.SameLine();
        var pickPath = ImGui.Button("另存為…###achExportPick");
        ImGui.SameLine();
        var toFolder = ImGui.Button("存到插件資料夾###achExportFolder");

        if (empty) ImGui.EndDisabled();

        TcUi.InfoMarker(
            "匯出目前篩選結果的完整清單（不受畫面捲動影響）：編號、大類、分類、名稱、說明、點數、獎勵道具、稱號、完成狀態與這次登入讀到的進度。" +
            "不知道的進度留空，不寫成 0；檔案裡不含角色名。CSV 是帶 BOM 的 UTF-8，可以直接用試算表開。");

        if (pickPath && !empty)
        {
            var extension = exportJson ? ".json" : ".csv";
            var baseName = $"Achievements-{DateTime.Now:yyyyMMdd-HHmmss}";
            var rows = SnapshotExportRows();
            var json = exportJson;
            fileDialog ??= new FileDialogManager();
            fileDialog.SaveFileDialog("匯出成就", extension, baseName, extension, (ok, path) =>
            {
                if (ok && !string.IsNullOrWhiteSpace(path)) StartExport(rows, json, path);
            }, EnsureExportDirectory(), false);
        }

        if (toFolder && !empty)
        {
            var fileName = $"Achievements-{DateTime.Now:yyyyMMdd-HHmmss}{(exportJson ? ".json" : ".csv")}";
            StartExport(SnapshotExportRows(), exportJson, Path.Combine(ExportDirectory(), fileName));
        }

        var status = Volatile.Read(ref exportStatus);
        if (status.Length > 0)
            TcUi.Status(Volatile.Read(ref exportFailed) ? TcTone.Error : TcTone.Unknown, status);

        fileDialog?.Draw();
    }

    private static string? EnsureExportDirectory()
    {
        try
        {
            return Directory.CreateDirectory(ExportDirectory()).FullName;
        }
        catch (Exception ex)
        {
            Svc.Log.Information($"[AchievementProgressTracker] 建立匯出資料夾失敗（{ex.GetType().Name}），選檔視窗改從預設位置開。");
            return null;
        }
    }

    private List<ExportRow> SnapshotExportRows()
    {
        var rows = new List<ExportRow>(browseResults.Count);
        foreach (var row in browseResults)
        {
            var status = CompletionOf(row.Id) switch
            {
                Completion.Complete => "已完成",
                Completion.Incomplete => "未完成",
                _ => "不知道",
            };

            uint? current = null;
            uint? max = null;
            string? readAt = null;
            if (sessionProgress.TryGetValue(row.Id, out var sample))
            {
                current = sample.Current;
                max = sample.Max;
                readAt = new DateTime(sample.AtUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            }

            rows.Add(new ExportRow(row.Id, row.KindName, row.CategoryName, row.Name, row.Description, row.Points,
                row.RewardItem, row.RewardTitle, status, current, max, readAt));
        }

        return rows;
    }

    private void StartExport(List<ExportRow> rows, bool json, string path)
    {
        var fileName = Path.GetFileName(path);
        Volatile.Write(ref exportFailed, false);
        Volatile.Write(ref exportStatus, $"匯出中：{fileName}…");

        _ = Task.Run(() =>
        {
            try
            {
                var content = json ? BuildJson(rows) : BuildCsv(rows);
                var body = new UTF8Encoding(false).GetBytes(content);
                byte[] bytes = json ? body : [.. Encoding.UTF8.GetPreamble(), .. body];

                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                var temp = path + ".tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, true);

                Volatile.Write(ref exportStatus, $"已匯出 {rows.Count} 筆：{path}");
                Svc.Log.Information($"[AchievementProgressTracker] 已匯出 {rows.Count} 筆成就到 {fileName}。");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref exportFailed, true);
                Volatile.Write(ref exportStatus, $"匯出失敗：{ex.Message}");
                Svc.Log.Warning($"[AchievementProgressTracker] 匯出 {fileName} 失敗：{ex.GetType().Name}");
            }
        });
    }

    private static string BuildCsv(List<ExportRow> rows)
    {
        var sb = new StringBuilder();
        sb.Append("編號,大類,分類,名稱,說明,點數,獎勵道具,稱號,完成狀態,目前進度,目標,進度讀取時間\r\n");
        foreach (var r in rows)
        {
            sb.Append(r.Id).Append(',')
              .Append(Csv(r.Kind)).Append(',')
              .Append(Csv(r.Category)).Append(',')
              .Append(Csv(r.Name)).Append(',')
              .Append(Csv(r.Description)).Append(',')
              .Append(r.Points).Append(',')
              .Append(Csv(r.RewardItem)).Append(',')
              .Append(Csv(r.RewardTitle)).Append(',')
              .Append(Csv(r.Status)).Append(',')
              .Append(r.ProgressCurrent?.ToString() ?? string.Empty).Append(',')
              .Append(r.ProgressMax?.ToString() ?? string.Empty).Append(',')
              .Append(Csv(r.ProgressReadAt ?? string.Empty)).Append("\r\n");
        }

        return sb.ToString();
    }

    private static string Csv(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static string BuildJson(List<ExportRow> rows) =>
        JsonSerializer.Serialize(rows, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
}
