using System.IO;
using System.Net;
using System.Text.Json;
using EliteSIP.App.PanelLine;
using EliteSIP.App.Settings;
using EliteSIP.PanelLink;

namespace EliteSIP.App.Tests;

/// <summary>
/// Журнал машины для Spark: что попадает в события и что из них уходит на
/// сервер. Отправку саму не проверяем — у неё нет канала без заводской
/// настройки, — проверяем буфер и формат, которые и есть контракт с сервером.
/// </summary>
public sealed class ClientEventLogTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("elitesip-events-").FullName;
    private DateTimeOffset _now = new(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);

    private string FilePath => Path.Combine(_directory, ClientEventLog.FileName);

    private ClientEventLog Make() => new(FilePath, () => _now);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Receipt_is_reported_once_and_only_by_the_installed_version()
    {
        var log = Make();
        var maintenance = new MaintenanceSettings();
        var before = new Version(1, 0, 2);
        var after = new Version(1, 0, 3);
        var receipt = new UpdateReceipt(Guid.NewGuid(), before, after);

        log.ReportConfirmedUpdate(receipt, before, maintenance);
        Assert.Empty(log.Pending);
        log.ReportConfirmedUpdate(receipt, after, maintenance);
        log.ReportConfirmedUpdate(receipt, after, maintenance);
        Make().ReportConfirmedUpdate(receipt, after, new MaintenanceSettings());

        var item = Assert.Single(Make().Pending);
        Assert.Equal(ClientEventLog.Kind.Update, item.Kind);
        Assert.Contains(receipt.OperationId.ToString("N"), item.Message);
        Assert.Equal(receipt.OperationId, maintenance.LastReportedUpdate);
    }

    [Fact]
    public async Task Background_persistence_keeps_only_the_latest_bounded_queue()
    {
        using var log = new ClientEventLog(FilePath, () => _now, backgroundPersistence: true);
        for (int i = 0; i < ClientEventLog.Capacity + 10; i++)
        {
            log.NoteConnection($"event {i}");
        }

        await log.FinishSessionAsync();
        using var recovered = Make();
        Assert.Equal(ClientEventLog.Capacity, recovered.Pending.Count);
        Assert.Equal("event 10", recovered.Pending[0].Message);
        Assert.Equal($"event {ClientEventLog.Capacity + 9}", recovered.Pending[^1].Message);
    }

    [Fact]
    public void Audio_models_and_local_ip_changes_survive_until_spark_upload()
    {
        using var log = Make();
        log.NoteAudio("Звук, микрофон исчез: Jabra Evolve2 40 (USB)", warning: true);
        log.NoteConnection("Сеть eth0: 192.0.2.2 → 192.0.2.3");

        var pending = Make().Pending;
        Assert.Collection(pending,
            audio =>
            {
                Assert.Equal(ClientEventLog.Kind.Config, audio.Kind);
                Assert.Equal(ClientEventLog.Level.Warning, audio.Level);
                Assert.Contains("Jabra Evolve2 40", audio.Message, StringComparison.Ordinal);
            },
            network =>
            {
                Assert.Equal(ClientEventLog.Kind.Connection, network.Kind);
                Assert.Contains("192.0.2.2 → 192.0.2.3", network.Message, StringComparison.Ordinal);
            });
    }

    [Fact]
    public void AnsweredCallCarriesDurationAndOptionalPeer()
    {
        var log = Make();

        log.CallStarted("c1", incoming: true);
        log.CallAnswered("c1");
        _now = _now.AddSeconds(42);
        log.CallFinished("c1", "собеседник положил трубку", failed: false);

        var item = Assert.Single(log.Pending);
        Assert.Equal(ClientEventLog.Kind.Call, item.Kind);
        Assert.Equal("in", item.Direction);
        Assert.Equal(42, item.DurationSeconds);
        Assert.Equal("Входящий звонок завершён", item.Message);
    }

    /// <summary>По признаку раздачи Spark собирает имена линий; у прочих звонков поля нет.</summary>
    [Fact]
    public void Distribution_flag_travels_only_with_distribution_calls()
    {
        var log = Make();

        log.CallStarted("c1", incoming: true, "710", "GORACHAYA RAZDACHACall Center", distribution: true);
        log.CallFinished("c1", "отбой", failed: false);
        log.CallStarted("c2", incoming: true, "132", "Semenov_Artyom");
        log.CallFinished("c2", "отбой", failed: false);
        log.CallStarted("c3", incoming: false, "710", "x", distribution: true);
        log.CallFinished("c3", "отбой", failed: false);

        Assert.Equal([true, null, null], Make().Pending.Select(item => item.Distribution));
        using var data = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.True(data.RootElement[0].GetProperty("distribution").GetBoolean());
        Assert.False(data.RootElement[1].TryGetProperty("distribution", out _));
    }

    [Fact]
    public void UnansweredFailedCallIsWarning()
    {
        var log = Make();

        log.CallStarted("c1", incoming: false);
        log.CallFinished("c1", "занято", failed: true);

        var item = Assert.Single(log.Pending);
        Assert.Equal(ClientEventLog.Level.Warning, item.Level);
        Assert.Null(item.DurationSeconds);
        Assert.Equal("Исходящий звонок без ответа: занято", item.Message);
    }

    [Fact]
    public void UnknownCallFinishIsIgnored()
    {
        var log = Make();

        log.CallFinished("never-started", "отбой", failed: false);

        Assert.Empty(log.Pending);
    }

    [Fact]
    public void Call_peer_fields_survive_restart_and_use_server_names()
    {
        var log = Make();
        log.CallStarted("c1", incoming: true, "+79991234567", "Иван Петров");
        log.CallAnswered("c1");
        log.CallFinished("c1", "отбой", failed: false);
        var item = Assert.Single(Make().Pending);
        Assert.Equal("+79991234567", item.PeerNumber);
        Assert.Equal("Иван Петров", item.PeerName);
        using var data = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.Equal("Иван Петров", data.RootElement[0].GetProperty("peer_name").GetString());
    }

    [Fact]
    public void Crash_survives_restart_and_unclean_exit_is_reported_without_claiming_cause()
    {
        using var log = Make();
        log.BeginSession();
        log.NoteCrash(new InvalidOperationException("injected crash"), survived: false);
        log.EndSession();
        using var restarted = Make();
        restarted.BeginSession();
        Assert.Single(restarted.Pending, item => item.Kind == ClientEventLog.Kind.Crash);
        Assert.Contains(restarted.Pending, item => item.Kind == ClientEventLog.Kind.Connection
            && item.Message.Contains("без штатного выхода", StringComparison.Ordinal));
        restarted.EndSession();
        using var next = Make();
        var before = next.Pending.Count;
        next.BeginSession();
        Assert.Equal(before + 1, next.Pending.Count);
        next.EndSession();
    }

    [Fact]
    public void Survived_error_does_not_mark_clean_shutdown_as_crash_and_secrets_are_redacted()
    {
        using var log = Make();
        log.BeginSession();
        log.NoteCrash(new IOException("password=sample-secret"), survived: true);
        log.EndSession();
        var crash = Assert.Single(log.Pending, item => item.Kind == ClientEventLog.Kind.Crash);
        Assert.DoesNotContain("sample-secret", crash.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(FilePath + ".session"));
    }

    [Fact]
    public void RegistrationIsLoggedOnTransitionsOnly()
    {
        var log = Make();

        // Снятие без регистрации — не событие.
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Unregistered(ByOperator: false));
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Registered());

        // Продление идущей регистрации — тоже.
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Registered());
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Unregistered(ByOperator: false));
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Failed("неверный пароль", 403));

        Assert.Collection(
            log.Pending,
            item => Assert.Equal(ClientEventLog.Level.Info, item.Level),
            item => Assert.Equal(ClientEventLog.Level.Warning, item.Level),
            item =>
            {
                Assert.Equal(ClientEventLog.Level.Error, item.Level);
                Assert.Equal(403, item.SipCode);
            });
    }

    /// <summary>Spark поднимает тревогу по виду «audio» — имя вида и есть контракт.</summary>
    [Fact]
    public void Headset_events_travel_as_audio_kind()
    {
        var log = Make();
        log.Record(ClientEventLog.Kind.Audio, ClientEventLog.Level.Warning, "гарнитура не отвечает вне звонка");

        using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
        var item = document.RootElement[0];
        Assert.Equal("audio", item.GetProperty("kind").GetString());
        Assert.Equal("warning", item.GetProperty("level").GetString());
    }

    [Fact]
    public void RepeatedErrorWithinMinuteIsDropped()
    {
        var log = Make();

        log.NoteError("сокет закрыт");
        _now = _now.AddSeconds(30);
        log.NoteError("сокет закрыт");
        _now = _now.AddSeconds(31);
        log.NoteError("сокет закрыт");

        Assert.Equal(2, log.Pending.Count);
    }

    [Fact]
    public void SecretsAreRedacted()
    {
        var log = Make();

        log.NoteError("Authorization: Digest username=\"205\", response=\"abc123\"");

        var item = Assert.Single(log.Pending);
        Assert.DoesNotContain("abc123", item.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BufferIsCappedOldestFirst()
    {
        var log = Make();

        for (var index = 0; index < ClientEventLog.Capacity + 5; index++)
        {
            _now = _now.AddMinutes(2);
            log.NoteError($"ошибка {index}");
        }

        Assert.Equal(ClientEventLog.Capacity, log.Pending.Count);
        Assert.Equal("ошибка 5", log.Pending[0].Message);
    }

    [Fact]
    public void EventsSurviveRestart()
    {
        Make().NoteError("до перезапуска");

        var item = Assert.Single(Make().Pending);
        Assert.Equal("до перезапуска", item.Message);
    }

    [Fact]
    public void FileUsesServerFieldNames()
    {
        var log = Make();
        log.CallStarted("c1", incoming: false);
        log.CallAnswered("c1");
        _now = _now.AddSeconds(5);
        log.CallFinished("c1", "отбой", failed: false);

        using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
        var item = document.RootElement[0];

        Assert.Equal("2026-10-17T12:00:05Z", item.GetProperty("ts").GetString());
        Assert.Equal("call", item.GetProperty("kind").GetString());
        Assert.Equal("info", item.GetProperty("level").GetString());
        Assert.Equal("out", item.GetProperty("direction").GetString());
        Assert.Equal(5, item.GetProperty("duration_s").GetInt32());

        // Пустые поля не пишутся: сервер отличает «нет кода» от нуля.
        Assert.False(item.TryGetProperty("sip_code", out _));
    }

    [Fact]
    public void OperatorGoingOfflineIsInfoNotWarning()
    {
        var log = Make();

        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Registered());
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Unregistered(ByOperator: true));

        var item = log.Pending[^1];
        Assert.Equal(ClientEventLog.Level.Info, item.Level);
        Assert.Equal("Оператор отключился от АТС", item.Message);
    }

    [Fact]
    public void ShutdownReasonSignsTheUnregistration()
    {
        var log = Make();

        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Registered());

        // Первая названная причина главнее: обновление закрывает приложение
        // тем же выходом, что и кнопка.
        log.NoteShutdown("установка обновления");
        log.NoteShutdown("выход из приложения");
        log.NoteRegistration(new ClientEventLog.RegistrationSummary.Unregistered(ByOperator: false));

        var item = log.Pending[^1];
        Assert.Equal(ClientEventLog.Level.Info, item.Level);
        Assert.Equal("Регистрация снята: установка обновления", item.Message);
    }

    [Fact]
    public void BatchRespectsCountAndSize()
    {
        var log = Make();
        var text = new string('ж', ClientEventLog.MessageLimit);
        for (var index = 0; index < ClientEventLog.MaxBatchEvents; index++)
        {
            _now = _now.AddMinutes(2);
            log.NoteError(text + index);
        }

        var pending = log.Pending;

        // Пятьсот сообщений по пятьсот знаков кириллицы — вдвое больше предела
        // сервера: пачка обязана остановиться по объёму, а не по счёту.
        var batch = ClientEventLog.Batch(pending, ClientEventLog.MaxBatchEvents, ClientEventLog.MaxBatchBytes);
        Assert.InRange(batch.Count, 1, ClientEventLog.MaxBatchEvents - 1);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(batch).Length <= 256 << 10);

        Assert.Equal(3, ClientEventLog.Batch(pending, 3, ClientEventLog.MaxBatchBytes).Count);

        // Первое событие берётся всегда, иначе буфер не продвинется.
        Assert.Single(ClientEventLog.Batch(pending, ClientEventLog.MaxBatchEvents, maxBytes: 1));
    }

    [Fact]
    public void ForgetStopsWritingTheFile()
    {
        var log = Make();
        log.NoteError("до сброса");

        log.Forget();
        File.Delete(FilePath);
        log.NoteError("после сброса");

        Assert.Empty(log.Pending);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task SendWithoutStartDoesNothing()
    {
        var calls = 0;
        var log = new ClientEventLog(FilePath, () => _now)
        {
            Transport = (_, _) =>
            {
                calls++;
                return Task.FromResult(new ClientEventLog.SendResult(HttpStatusCode.NoContent, null));
            },
        };

        log.NoteError("ошибка");
        await log.SendAsync();

        Assert.Equal(0, calls);
        Assert.Single(log.Pending);
    }

    [Fact]
    public async Task Exit_flush_has_bounded_wait_and_preserves_events_when_transport_ignores_cancellation()
    {
        var completion = new TaskCompletionSource<ClientEventLog.SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new EliteSIP.App.Settings.AppSettings();
        settings.Panel.InstallationID = "test-machine";
        settings.Panel.SetChannelKey("test-key");
        using var log = new ClientEventLog(FilePath)
        {
            LogsAddress = () => new Uri("https://channel.test/logs"),
            Transport = (_, _) => completion.Task,
        };
        log.Start(() => settings, _ => { });
        log.BeginSession();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await log.FinishSessionAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.Contains(Make().Pending, item => item.Message.StartsWith("Приложение закрыто", StringComparison.Ordinal));
        completion.SetResult(new(HttpStatusCode.ServiceUnavailable, null));
    }

    [Fact]
    public void Legacy_events_keep_absent_peer_fields_and_peer_values_are_redacted()
    {
        File.WriteAllText(FilePath, "[{\"ts\":\"2026-10-01T00:00:00Z\",\"kind\":\"call\",\"level\":\"info\",\"message\":\"legacy\"}]");
        using var log = Make();
        Assert.Null(Assert.Single(log.Pending).PeerNumber);
        log.CallStarted("new", true, "123\r\n456", "password=hidden-secret");
        log.CallFinished("new", "done", false);
        Assert.DoesNotContain("hidden-secret", File.ReadAllText(FilePath));
        Assert.Equal("123  456", log.Pending[^1].PeerNumber);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        }
    }
}
