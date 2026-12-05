using System.Net;
using System.Text;

namespace GameTuner.Core.Memory;

public static class MemoryReportService
{
    public static void ExportHtmlReport(
        string filePath,
        SystemMemorySnapshot snapshot,
        RamHardwareInfo hardware,
        IReadOnlyList<ProcessMemoryItem> topProcesses,
        MemorySettings settings)
    {
        bool isEn = L.En;
        string dir = isEn ? "ltr" : "rtl";
        string lang = isEn ? "en" : "ar";

        var sb = new StringBuilder();
        sb.AppendLine($"<!DOCTYPE html><html lang=\"{lang}\" dir=\"{dir}\"><head><meta charset=\"utf-8\"/>");
        sb.AppendLine($"<title>GamePulse RAM Report - {DateTime.Now:yyyy-MM-dd HH:mm}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:'Segoe UI',Tahoma,sans-serif;background:#1C1E36;color:#E9ECFA;margin:24px;}");
        sb.AppendLine(".card{background:#252847;border:1px solid #3B4068;border-radius:16px;padding:18px;margin-bottom:18px;}");
        sb.AppendLine("h1,h2{margin-top:0;color:#9DB2FF;} .grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:12px;}");
        sb.AppendLine(".stat{background:#1C1E36;border-radius:10px;padding:12px;} .label{color:#A6AED4;font-size:12px;} .val{font-size:20px;font-weight:bold;margin-top:4px;}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;margin-top:10px;} th,td{padding:10px;border-bottom:1px solid #3B4068;text-align:start;} th{color:#A6AED4;background:#1C1E36;}");
        sb.AppendLine("</style></head><body>");

        sb.AppendLine($"<h1>⚡ GamePulse — {(isEn ? "System Memory Report" : "تقرير حالة الرام والأداء")}</h1>");
        sb.AppendLine($"<p style='color:#A6AED4'>{(isEn ? "Generated at" : "تاريخ التقرير")}: {DateTime.Now:yyyy/MM/dd HH:mm:ss}</p>");

        sb.AppendLine("<div class='card'><div class='grid'>");
        AppendStat(sb, isEn ? "Usage" : "نسبة الاستخدام", $"{snapshot.UsagePercent:F1}%");
        AppendStat(sb, isEn ? "Used RAM" : "الرام المستخدمة", ProcessMemoryItem.FormatBytes(snapshot.UsedBytes));
        AppendStat(sb, isEn ? "Available RAM" : "الرام المتاحة", ProcessMemoryItem.FormatBytes(snapshot.AvailableBytes));
        AppendStat(sb, isEn ? "Total RAM" : "إجمالي الرام", ProcessMemoryItem.FormatBytes(snapshot.TotalBytes));
        AppendStat(sb, isEn ? "RAM Hardware" : "مواصفات الرام", $"{hardware.MemoryType} {(hardware.SpeedMHz > 0 ? $"{hardware.SpeedMHz} MHz" : "")} ({hardware.UsedSlots}/{hardware.TotalSlots})");
        AppendStat(sb, isEn ? "Saved Today" : "الموفّر اليوم", ProcessMemoryItem.FormatBytes((ulong)Math.Max(0, settings.TotalFreedTodayBytes)));
        sb.AppendLine("</div></div>");

        sb.AppendLine($"<div class='card'><h2>{(isEn ? "Top Memory Consumers" : "أكثر البرامج استهلاكاً للرام")}</h2>");
        sb.AppendLine($"<table><thead><tr><th>{(isEn ? "Application" : "البرنامج")}</th><th>{(isEn ? "Category" : "التصنيف")}</th><th>{(isEn ? "RAM" : "الاستهلاك")}</th><th>{(isEn ? "Share" : "النسبة")}</th></tr></thead><tbody>");
        foreach (var p in topProcesses.Take(30))
            sb.AppendLine($"<tr><td>{WebUtility.HtmlEncode(p.DisplayName)}</td><td>{WebUtility.HtmlEncode(p.CategoryLabel)}</td><td>{p.FormattedMemory}</td><td>{p.FormattedShare}</td></tr>");
        sb.AppendLine("</tbody></table></div>");

        if (settings.History.Count > 0)
        {
            sb.AppendLine($"<div class='card'><h2>{(isEn ? "Recent Optimization History" : "سجل عمليات التحسين الأخيرة")}</h2>");
            sb.AppendLine($"<table><thead><tr><th>{(isEn ? "Time" : "الوقت")}</th><th>{(isEn ? "Trigger" : "المصدر")}</th><th>{(isEn ? "Details" : "التفاصيل")}</th><th>{(isEn ? "Freed" : "المحرّر")}</th></tr></thead><tbody>");
            foreach (var h in settings.History.Take(20))
                sb.AppendLine($"<tr><td>{h.FormattedDate} {h.FormattedTime}</td><td>{WebUtility.HtmlEncode(h.Trigger)}</td><td>{WebUtility.HtmlEncode(h.DetailsText)}</td><td>{WebUtility.HtmlEncode(h.FormattedFreed)}</td></tr>");
            sb.AppendLine("</tbody></table></div>");
        }

        sb.AppendLine("</body></html>");
        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    private static void AppendStat(StringBuilder sb, string label, string value)
    {
        sb.AppendLine($"<div class='stat'><div class='label'>{WebUtility.HtmlEncode(label)}</div><div class='val'>{WebUtility.HtmlEncode(value)}</div></div>");
    }
}
