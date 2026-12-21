using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Alerts;

public enum AlertKind
{
    Test,
    Crash,
    BackupFailed,
    FilesNotSaved,
    RecoveryFailed,
    Overdue,
    DriveDamaged,
}

/// <summary>
/// An alert for whoever looks after this PC. It's built only from fixed codes and counts, because the service
/// that carries it can be read by anyone who knows the topic. There is deliberately nowhere to put a file name.
/// </summary>
public sealed record Alert(AlertKind Kind, string Code, int Saved, int Total, IReadOnlyDictionary<ProblemKind, int> Problems, int? Days, DateTime FirstUtc, int Times = 1)
{
    private static readonly IReadOnlyDictionary<ProblemKind, int> None = new Dictionary<ProblemKind, int>();

    public static Alert ForTest(DateTime now) => new(AlertKind.Test, "Test", 0, 0, None, null, now);

    public static Alert ForOverdue(int days, DateTime now) => new(AlertKind.Overdue, "Overdue", 0, 0, None, days, now);

    public static Alert ForCrash(Exception e, DateTime now) => new(AlertKind.Crash, Describe(e), 0, 0, None, null, now);

    public static Alert ForError(AlertKind kind, Exception e, DateTime now) => new(kind, Describe(e), 0, 0, None, null, now);

    /// <summary>Returns null when there's nothing worth telling anyone about.</summary>
    public static Alert? ForResult(BackupResult result, DateTime now)
    {
        var counts = result.Problems.GroupBy(p => p.Kind).ToDictionary(g => g.Key, g => g.Count());
        return result.Outcome switch
        {
            BackupOutcome.NotEnoughSpace or BackupOutcome.ManyFilesChanged =>
                new(AlertKind.BackupFailed, result.Outcome.ToString(), result.FilesSaved, result.FilesToSave, counts, null, now),

            // Open programs and files in use sort themselves out next time.
            BackupOutcome.Finished when result.FilesRepaired > 0 || result.Problems.Any(p => p.Kind is ProblemKind.Damaged or ProblemKind.MissingFromDrive) =>
                new(AlertKind.DriveDamaged, "Damaged", result.FilesRepaired, result.FilesVerified, counts, null, now),
            BackupOutcome.Finished when result.Problems.Any(p => p.Kind is not (ProblemKind.ProgramOpen or ProblemKind.InUse or ProblemKind.KeptChanging or ProblemKind.OnlineOnly)) =>
                new(AlertKind.FilesNotSaved, "Finished", result.FilesSaved, result.FilesToSave, counts, null, now),
            _ => null,
        };
    }

    public string ToText(string appVersion, string windowsVersion)
    {
        var text = new StringBuilder(Kind switch
        {
            AlertKind.Test => "Test alert. Alerts are working.",
            AlertKind.Crash => "The app stopped unexpectedly.",
            AlertKind.BackupFailed => "A backup couldn't finish.",
            AlertKind.FilesNotSaved => "A backup finished, but some files weren't saved.",
            AlertKind.RecoveryFailed => "Getting files back didn't work.",
            AlertKind.DriveDamaged => $"A check of the backup drive found damaged or missing files. {Saved} saved again.",
            _ => $"No backup for {Days} days.",
        });
        if (Kind is not (AlertKind.Test or AlertKind.Overdue))
        {
            text.Append($"\nCode: {Code}");
        }

        if (Total > 0 && Kind != AlertKind.DriveDamaged)
        {
            text.Append($"\nSaved {Saved} of {Total} files");
        }

        foreach (var (kind, count) in Problems)
        {
            text.Append($"\n{kind}: {count}");
        }

        if (Times > 1)
        {
            text.Append($"\nHappened {Times} times");
        }

        return text.Append($"\nVersion {appVersion}, Windows {windowsVersion}").ToString();
    }

    /// <summary>The kind of error and where in our own code it happened. The error's message is left out because it can contain file paths.</summary>
    private static string Describe(Exception e)
    {
        var inner = e;
        while (inner is AggregateException or System.Reflection.TargetInvocationException && inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        var where = new StackTrace(inner).GetFrames()
            .Select(f => f.GetMethod())
            .Where(m => m?.DeclaringType?.Namespace?.StartsWith("BackupBackup", StringComparison.Ordinal) == true)
            .Select(m => $"{m!.DeclaringType!.Name}.{m.Name}")
            .Take(3);
        return $"{inner.GetType().Name} 0x{inner.HResult:X8} at {string.Join(" < ", where)}";
    }
}

/// <summary>The private topic alerts are sent to. Knowing it is all it takes to read them, so it must be hard to guess.</summary>
public static partial class SupportCode
{
    public static string Create() => "backup-" + RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 24);

    public static bool IsValid(string code) => Allowed().IsMatch(code);

    /// <summary>A link the ntfy Android app opens straight to the topic, subscribing to it. Shown as a QR code.</summary>
    public static string PhoneLink(string code) => $"ntfy://ntfy.sh/{code}?display=Backup+Backup";

    /// <summary>The squares of a QR code for the link, true for dark.</summary>
    public static bool[,] QrCode(string code)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(PhoneLink(code), QRCoder.QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        var squares = new bool[rows.Count, rows.Count];
        for (var y = 0; y < rows.Count; y++)
        {
            for (var x = 0; x < rows.Count; x++)
            {
                squares[y, x] = rows[y][x];
            }
        }

        return squares;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{16,64}$")]
    private static partial Regex Allowed();
}

/// <summary>Sends alerts through ntfy.sh. Anything that can't be sent now waits for later, and nothing here can stop a backup.</summary>
public sealed class AlertSender(string queuePath, HttpClient http, Func<string?> supportCode, string appVersion, string windowsVersion, Func<DateTime>? utcNow = null)
{
    private const int MostPerDay = 6;
    private const int MostWaiting = 20;
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(24);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);

    public DateTime Now => _now();

    /// <summary>Remembers an alert for sending. Repeats within a day are counted rather than sent again.</summary>
    public async Task AddAsync(Alert alert)
    {
        if (supportCode() is null)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = Load();
            var key = $"{alert.Kind} {alert.Code}";
            var waiting = state.Waiting.FindIndex(a => a.Kind == alert.Kind && a.Code == alert.Code);
            if (waiting >= 0)
            {
                state.Waiting[waiting] = state.Waiting[waiting] with { Times = state.Waiting[waiting].Times + 1 };
            }
            else if (alert.Kind == AlertKind.Test || !state.Sent.TryGetValue(key, out var sent) || _now() - sent >= RepeatAfter)
            {
                state.Waiting.Add(alert);
                state.Waiting.RemoveRange(0, Math.Max(0, state.Waiting.Count - MostWaiting));
            }

            Save(state);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Tries to send what's waiting. Returns false if something is still waiting afterwards.</summary>
    public async Task<bool> SendWaitingAsync(CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (supportCode() is not { } code || !SupportCode.IsValid(code))
            {
                return false;
            }

            var state = Load();
            foreach (var old in state.Sent.Where(s => _now() - s.Value >= RepeatAfter).ToList())
            {
                state.Sent.Remove(old.Key);
            }

            foreach (var alert in state.Waiting.ToList())
            {
                if (alert.Kind != AlertKind.Test && state.Sent.Count >= MostPerDay)
                {
                    continue;
                }

                if (!await SendAsync(code, alert, cancel).ConfigureAwait(false))
                {
                    break;
                }

                state.Waiting.Remove(alert);
                if (alert.Kind != AlertKind.Test)
                {
                    state.Sent[$"{alert.Kind} {alert.Code}"] = _now();
                }
            }

            Save(state);
            return state.Waiting.Count == 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> SendAsync(string code, Alert alert, CancellationToken cancel)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://ntfy.sh/{code}")
            {
                Content = new StringContent(alert.ToText(appVersion, windowsVersion), Encoding.UTF8, new MediaTypeHeaderValue("text/plain")),
            };
            request.Headers.Add("Title", "Backup Backup");
            request.Headers.Add("Tags", alert.Kind == AlertKind.Test ? "white_check_mark" : "warning");
            using var response = await http.SendAsync(request, cancel).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    private State Load()
    {
        try
        {
            return AtomicFile.Read(queuePath, text => JsonSerializer.Deserialize<State>(text, CoreJson.Compact)) ?? new State([], []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new State([], []);
        }
    }

    private void Save(State state)
    {
        try
        {
            AtomicFile.Write(queuePath, JsonSerializer.Serialize(state, CoreJson.Compact));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An alert is never worth interrupting anything for.
        }
    }

    private sealed record State(List<Alert> Waiting, Dictionary<string, DateTime> Sent);
}
