using System.Text;
using System.Text.Json.Serialization;

namespace QwenPaw.Diagnostics;

[JsonConverter(typeof(JsonStringEnumConverter<DoctorStatus>))]
public enum DoctorStatus { Pass, Warning, Error, Skipped }

public sealed record DoctorFinding(string Code, string Area, DoctorStatus Status, string Message, string? Action = null);

/// <summary>Findings use fixed messages and counts so callers can share them without exporting profile data.</summary>
public sealed class DoctorReport
{
    internal DoctorReport(List<DoctorFinding> findings) => Findings = findings.AsReadOnly();

    public IReadOnlyList<DoctorFinding> Findings { get; }
    public int Passed => Count(DoctorStatus.Pass);
    public int Warnings => Count(DoctorStatus.Warning);
    public int Errors => Count(DoctorStatus.Error);
    public int Skipped => Count(DoctorStatus.Skipped);
    public bool Healthy => Errors == 0;

    private int Count(DoctorStatus status) => Findings.Count(item => item.Status == status);

    public string Summary() =>
        $"{Passed} passed · {Warnings} {(Warnings == 1 ? "warning" : "warnings")} · " +
        $"{Errors} {(Errors == 1 ? "error" : "errors")} · {Skipped} skipped";

    public string Format()
    {
        var text = new StringBuilder();
        text.Append($"Local checks · {Summary()}");
        foreach (var item in Findings)
        {
            text.AppendLine().Append($"[{item.Status}] {item.Area} · {item.Message}");
            if (item.Action is { } action) text.Append(' ').Append(action);
        }
        return text.ToString();
    }
}
