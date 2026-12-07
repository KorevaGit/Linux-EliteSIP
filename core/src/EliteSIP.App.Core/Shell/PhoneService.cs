using System.Collections.Concurrent;
using EliteSIP.Diagnostics;
using EliteSIP.App.Platform;
using EliteSIP.App.Incoming;
using EliteSIP.App.Panel;
using EliteSIP.App.PanelLine;
using EliteSIP.App.Resources;
using EliteSIP.App.Settings;
using EliteSIP.Audio;
using EliteSIP.CallHistory;
using EliteSIP.Lines;
using EliteSIP.MediaCore;
using EliteSIP.SipCore;
using EliteSIP.SipCore.Udp;

// Псевдонимы: транспорт называется одинаково у настроек и у SipCore, и без них
// имя двусмысленно в каждой строке этого файла.
using SettingsSite = EliteSIP.App.Settings.WorkplaceSite;
using SettingsTransport = EliteSIP.App.Settings.SipTransport;
using SignalingTransport = EliteSIP.SipCore.SipTransport;
using KnockSite = EliteSIP.SipCore.WorkplaceSite;

namespace EliteSIP.App.Shell;

/// <summary>
/// Телефон: то, что связывает окна с сигнализацией, звуком и историей.
/// </summary>
///
/// <remarks>
/// Это тот слой, который в оригинале назывался <c>AppModel</c>. Ниже него лежат
/// уже перенесённые пакеты — SipCore с транспортом (W2), MediaCore (W3),
/// тракт (W4), линии (W6), история (W7), — и ни один из них ничего не знает про
/// окна. Здесь они встречаются, и здесь же принимаются решения, которых нет ни
/// у одного из них порознь: когда поднимать медиа, что писать в историю и что
/// показать оператору вместо кода ответа.
///
/// <b>Входящий принимает человек</b> — пока администратор не включил автоподъём
/// (с 0.1.61, режимы «всегда», «по заголовку», «по списку номеров»). По
/// умолчанию он выключен, и просьбе сервера снять трубку самому
/// (<c>X-Autoanswer</c>) приложение не подчиняется: автоответ отдал бы лид
/// пустому месту — ровно то, от чего приложение и защищает. Окно и
/// разбор попытки живут в окне входящего (<see cref="IIncomingCallView"/>), здесь
/// остаётся то, что происходит после решения: 200 OK с нашим SDP и подъём
/// медиа — или 486, чтобы вызов вернулся в очередь следующему оператору, а не
/// висел до таймаута сервера.
/// </remarks>
public sealed class PhoneService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly PanelViewModel _panel;
    private readonly CallHistoryStore _history;
    private readonly IIncomingCallView _incoming;
    private string? _ringingWindowCallId;
    private readonly IUiThread _ui;
    private readonly IAudioPlatform _audio;

    /// <summary>Чем стучать; <see langword="null"/> — <see cref="SystemIcmpEcho"/>, путь Windows.</summary>
    private readonly Func<IIcmpEcho>? _icmpEcho;
    private readonly Action<string> _log;

    /// <summary>Гудки и рингтон. Живёт всё время работы: устройство берётся на звук.</summary>
    private readonly ISignalSounds _sounds;

    private SocketSipTransport? _transport;
    private PortKnocker? _knocker;
    private SipUserAgent? _agent;
    private VoiceAudioBus? _bus;
    private LineController? _lines;
    private CancellationTokenSource? _running;
    private Task? _pump;

    /// <summary>
    /// Подъём и снятие регистрации — строго по одному.
    /// </summary>
    ///
    /// <remarks>
    /// Их зовут сразу несколько источников: запуск, «сеть сменилась» и «машина
    /// проснулась» (после сна приходят оба), предустановка, «Не беспокоить». Оба
    /// метода ждут внутри, и без очереди второй вызов входил посреди первого: в
    /// `crash.log` 30 сентября 2026 дважды `NullReferenceException` в
    /// `DisconnectAsync` — первый уже обнулил агента, второй его освобождал. При
    /// другом порядке хуже: второй молча освобождал агента, только что поднятого
    /// первым, и софтфон показывал регистрацию, которой нет.
    /// </remarks>
    private readonly SemaphoreSlim _connection = new(1, 1);
    private long _connectionRequest;
    private bool _disposed;
    internal Action? RecoverConnection { get; set; }

    /// <summary>Вызов принят — автоподъёмом или в окне входящего. Ставит приложение.</summary>
    internal Action? Answered { get; set; }

    internal bool HasLocalRouteChanged() => _transport?.HasLocalRouteChanged() == true;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _mediaStarts = new();
    private readonly HashSet<string> _answering = new();
    private IReadOnlyList<LineView> _lineSnapshot = Array.Empty<LineView>();

    private CancellationToken MediaLifetime(string callId) =>
        _mediaStarts.GetOrAdd(callId, _ => new CancellationTokenSource()).Token;

    private void CancelMediaStart(string callId)
    {
        lock (_preAnswerGate)
        {
            if (_mediaStarts.TryRemove(callId, out var lifetime))
            {
                lifetime.Cancel();
            }
        }
    }

    /// <summary>Записи истории по Call-ID: их дописывают по ходу разговора.</summary>
    private readonly Dictionary<string, CallRecord> _records = [];

    /// <summary>Исходящий, на который ещё не ответили. <c>null</c> — такого нет.</summary>
    private string? _pendingCallId;

    /// <summary>
    /// Что слышно до ответа. Трогается под <see cref="_preAnswerGate"/>: пишет
    /// поток сигнализации, читает поток окна.
    /// </summary>
    private readonly Lock _preAnswerGate = new();

    /// <summary>Станция прислала 180 без SDP: гудки наши.</summary>
    private bool _ringbackWanted;

    /// <summary>Поток ранних медиа неотвеченного исходящего. Главнее наших гудков.</summary>
    private MediaSession? _earlySession;

    /// <summary>
    /// Тракт ранних медиа отказал. Второй раз до ответа его не дёргаем: каждая
    /// сверка линий повторяла бы ту же попытку и ту же строку в журнале.
    /// </summary>
    private bool _earlyAudioFailed;

    /// <summary>
    /// Медиа разговоров по Call-ID — и исходящих, и входящих.
    /// </summary>
    ///
    /// <remarks>
    /// До 11 сентября 2026 сессию входящего не держал никто: по отбою линия
    /// только отпускала звуковую карту, а сокет RTP, порт и приём оставались
    /// жить до выхода из программы. Потокобезопасный словарь — потому что
    /// принимают вызов на потоке окна, а кончается он на потоке сигнализации.
    /// </remarks>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MediaSession> _sessions = new();

    public PhoneService(
        AppSettings settings,
        PanelViewModel panel,
        CallHistoryStore history,
        IIncomingCallView incoming,
        IUiThread ui,
        IAudioPlatform audio,
        Action<string> log,
        Func<IIcmpEcho>? icmpEcho = null)
    {
        _settings = settings;
        _panel = panel;
        _panel.IsMicrophoneMuted = settings.Audio.MicrophoneMuted;
        _history = history;
        _incoming = incoming;
        _ui = ui;
        _audio = audio;
        _log = log;
        _icmpEcho = icmpEcho;
        _sounds = audio.CreateSignalSounds(log);
        SelfTest = new AudioSelfTest(audio.CreateEngine, log);

        _settings.Audio.PropertyChanged += OnAudioSettingsChanged;

        // Подписи раздач: снимок правил обновляется вместе со списком — его
        // меняет приехавший файл предустановок.
        QueueTitles.Use(_settings.Queues.Queues);
        _settings.Queues.Queues.CollectionChanged += (_, _) => QueueTitles.Use(_settings.Queues.Queues);

        // Фильтр входящих — тем же снимком: его читает поток приёма SIP.
        RefreshScreen();
        _settings.CallFilter.PropertyChanged += (_, _) => RefreshScreen();
        _settings.CallFilter.Rules.CollectionChanged += (_, _) => RefreshScreen();
        _settings.Panel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(PanelSettings.PresetID))
            {
                RefreshScreen();
            }
        };
        _settings.Account.PropertyChanged += (_, _) => RefreshScreen();

        // Такт статусов: раз в секунду, в потоке окна — статусы читают записи
        // звонков, а те живут там же. Работы на такте — сравнить пару
        // счётчиков, так что держать его включённым весь день дешевле, чем
        // следить, когда его включать.
        _monitor = ui.CreateTimer(TimeSpan.FromSeconds(1));
        _monitor.Tick += (_, _) => MonitorTick();
        _monitor.Start();
    }

    /// <summary>
    /// «Проверить микрофон и звук». Живёт здесь, а не в окне настроек: только
    /// телефон знает, когда начинается звонок, и снять проверку обязан он — до
    /// того, как звонок откроет устройство.
    /// </summary>
    public AudioSelfTest SelfTest { get; }

    /// <summary>
    /// Идёт ли что-нибудь, чему нужен звук: разговор, неотвеченный исходящий,
    /// входящий на экране. Проверку в это время не запускают.
    /// </summary>
    public bool IsCallActive =>
        _pendingCallId is not null
        || _incoming.IsVisible
        || !_sessions.IsEmpty
        || _panel.IsInCall;

    internal bool BlocksUpdateOffer => IsCallActive || _records.Count != 0;

    internal Action? IncomingCallEnded { get; set; }

    internal Action<string>? RecordSupportDiagnostic { get; set; }
    internal Action<bool, ReadOnlyMemory<byte>>? RecordSipTrace { get; set; }

    private MediaSession? _meterOwner;
    private long _meterSampledAt;
    private AudioLevels? _meterLevels;

    /// <summary>
    /// Уровни разговора для шкал. <c>null</c> — тракт свободен.
    /// </summary>
    ///
    /// <remarks>
    /// «Голос» — то, что уходит в линию, поэтому при нажатой кнопке микрофона
    /// или на удержании он ноль: в линию в это время не уходит ничего, и шкала,
    /// пляшущая под голос, обещала бы обратное.
    /// </remarks>
    public AudioLevels? TakeCallLevels()
    {
        var owner = _sessions.Values.FirstOrDefault(session => session.OwnsAudio);
        if (owner is null)
        {
            _meterOwner = null;
            _meterLevels = null;
            return null;
        }

        // Панель и настройки читают одну выборку: TakeLevels сбрасывает пики.
        long now = Environment.TickCount64;
        if (!ReferenceEquals(owner, _meterOwner) || now - _meterSampledAt >= 75)
        {
            _meterOwner = owner;
            _meterSampledAt = now;
            _meterLevels = _bus?.TakeLevels();
        }

        return (owner.IsMicrophoneMuted || owner.IsHeld) && _meterLevels is { } levels
            ? levels with { Voice = 0 }
            : _meterLevels;
    }

    /// <summary>Снимает проверку ради звонка. Возвращается, когда устройство отпущено.</summary>
    private void AbortSelfTestForCall(string why)
    {
        if (SelfTest.Abort())
        {
            _log($"проверка звука снята: {why}");
        }
    }

    /// <summary>Настройки звука, которые тракт применяет на ходу.</summary>
    private static readonly HashSet<string> LiveAudioSettings =
    [
        nameof(AudioSettings.InputDeviceId),
        nameof(AudioSettings.OutputDeviceId),
        nameof(AudioSettings.MicrophoneGain),
        nameof(AudioSettings.PlaybackVolume),
        nameof(AudioSettings.ReceiveGainControl),
        nameof(AudioSettings.AutomaticGainControl),
        nameof(AudioSettings.NoiseSuppression),
        nameof(AudioSettings.BackgroundVoiceSuppression),
        nameof(AudioSettings.ReleasesDeviceWhenIdle),
        nameof(AudioSettings.WindowsProcessing),
    ];

    private readonly object _audioApplyGate = new();
    private bool _audioApplyPending;
    private bool _audioApplyRunning;

    /// <summary>Правка в «Звуке» — в идущий разговор, а не «со следующего звонка».</summary>
    ///
    /// <remarks>
    /// До 11 сентября 2026 сессия получала настройки один раз, при подъёме, и
    /// ползунки громкости и переключатели в разговоре не делали ничего.
    ///
    /// Применяется с фонового потока: смена устройства пересобирает тракт, а
    /// это до полусекунды, которые окно настроек стояло бы колом. Правки
    /// склеиваются — ползунок, который тянут, шлёт десятки изменений в
    /// секунду, а применять имеет смысл последнее.
    /// </remarks>
    private void OnAudioSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        if (change.PropertyName is not string name || !LiveAudioSettings.Contains(name))
        {
            return;
        }

        // Ползунок, сдвинутый во время проверки, действует сразу и виден на
        // шкале. Применение дешёвое (громкость и усиление читаются на такте),
        // поэтому прямо здесь.
        if (SelfTest.IsRunning)
        {
            SelfTest.Apply(AudioConfiguration());
        }

        // Между звонками применять некуда: тракт возьмёт настройки при подъёме.
        if (_sessions.IsEmpty)
        {
            return;
        }

        lock (_audioApplyGate)
        {
            _audioApplyPending = true;
            if (_audioApplyRunning)
            {
                return;
            }

            _audioApplyRunning = true;
        }

        _ = Task.Run(ApplyAudioSettings);
    }

    private void ApplyAudioSettings()
    {
        while (true)
        {
            lock (_audioApplyGate)
            {
                if (!_audioApplyPending)
                {
                    _audioApplyRunning = false;
                    return;
                }

                _audioApplyPending = false;
            }

            var audio = AudioConfiguration();
            foreach (var session in _sessions.Values)
            {
                try
                {
                    session.ApplyAudio(audio);
                }
                catch (Exception failure) when (failure is VoiceAudioException
                                                    or ObjectDisposedException
                                                    or InvalidOperationException)
                {
                    // Разговор мог кончиться между правкой и применением, а
                    // устройство — отказать. Ни то ни другое не повод ронять
                    // окно настроек.
                    _log($"настройки звука не применились на ходу: {failure.Message}");
                }
            }
        }
    }

    /// <summary>Служебные звуки: их же берёт окно входящего под рингтон.</summary>
    public ISignalSounds Sounds => _sounds;

    /// <summary>Поднимает регистрацию по записанным настройкам.</summary>
    ///
    /// <remarks>
    /// Всё, чего не хватает для регистрации, называется в слоте беды словами, а
    /// не молчанием: панель без адреса или пароля выглядит сломанной, и оператор
    /// в этот момент звонит в поддержку вместо того, чтобы открыть настройки.
    /// </remarks>
    /// <param name="statusKey">
    /// Что написать на панели, пока регистрация поднимается: «Правлю сеть…»
    /// после смены сети, «Меняю номер…» после смены учётки. По умолчанию —
    /// «Подключаюсь…».
    /// </param>
    public async Task ConnectAsync(string? statusKey = null)
    {
        var request = Interlocked.Increment(ref _connectionRequest);
        await _connection.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_disposed || request != Interlocked.Read(ref _connectionRequest)) { return; }
            _panel.CanPlaceCall = false;
            if (_agent is not null)
            {
                ShowStatus(StatusSlot.Connection, "StatusDisconnecting", "clock");
            }

            await DisconnectCoreAsync().ConfigureAwait(true);

            ShowStatus(StatusSlot.Connection, statusKey ?? "StatusConnecting", "clock");
            await ConnectCoreAsync().ConfigureAwait(true);

            // Регистрация не поднималась вовсе — нет учётки или пароля: про
            // это говорит беда, а «подключаюсь» висел бы вечно.
            if (_agent is null)
            {
                ClearStatus(StatusSlot.Connection);
            }
        }
        finally
        {
            _connection.Release();
        }
    }

    private async Task ConnectCoreAsync()
    {
        var account = _settings.Account;
        var pbx = _settings.Pbx;
        var address = account.Domain.Length > 0 ? account.Domain : pbx.OfficeAddress;

        if (account.Username.Length == 0 || address.Length == 0)
        {
            Trouble("TroubleNoAccount", opensSettings: true);
            return;
        }

        var password = _settings.Credentials.Password();
        if (password is null)
        {
            // Пароль не расшифровался — файл настроек принесли с чужой машины.
            // Сказать это словами: отказ регистрации без объяснений заставляет
            // разбирать сеть там, где сломан не она.
            Trouble("TroubleNoPassword", opensSettings: true);
            return;
        }

        var transport = pbx.Transport switch
        {
            SettingsTransport.Tcp => SignalingTransport.Tcp,
            SettingsTransport.Tls => SignalingTransport.Tls,
            _ => SignalingTransport.Udp,
        };

        var sipAccount = new SipAccount
        {
            Username = account.Username,
            DisplayName = account.DisplayName,
            Domain = address,
            ServerPort = (ushort)pbx.Port,
            Transport = transport,
            RegistrationExpires = pbx.RegistrationExpirySeconds,
        };

        _transport = new SocketSipTransport(sipAccount.SignalingEndpoint, transport, TrustOf(pbx)) { Diagnostics = _log };

        // Трасса SIP — по переключателю в «Обслуживании».
        //
        // Он существовал с самого начала и не был подключён ни к чему: его
        // читали только настройки, чтобы сохранить. Разбирать по журналу, что
        // именно мы ответили на INVITE, было нечем.
        //
        // Пароль в `Authorization` и `Proxy-Authorization` затирается: трасса
        // уезжает в поддержку архивом, а пароль SIP — тот же, которым машина
        // регистрируется.
        if (_settings.Maintenance.LogsSipTrace)
        {
            const int traceBytes = 16 * 1024;
            _transport.Trace = RecordSipTrace ?? ((outgoing, data) =>
            {
                string prefix = outgoing ? "-> " : "<- ";
                string message = System.Text.Encoding.UTF8.GetString(data.Span[..Math.Min(data.Length, traceBytes)]);
                _log(prefix + LogRedaction.Redact(message)
                    + (data.Length > traceBytes ? " [SIP-трасса сокращена]" : string.Empty));
            });
        }

        // Стук по портам (W11): открыть себе дорогу до АТС перед регистрацией.
        // `null` означает «стучать не надо» — офисное место или выключенный
        // стук; агент в этом случае просто не делает лишнего шага.
        _knocker = PortKnocker.ForServer(
            address,
            account.Site is SettingsSite.Remote ? KnockSite.Remote : KnockSite.Office,
            _settings.PortKnock.ToSequence(),
            _log,
            _icmpEcho);

        if (_knocker is not null)
        {
            _log($"стук включён: {_settings.PortKnock.Steps.Count} шагов, "
                + $"{PortKnockPolicy.Explanation(address, KnockSite.Remote)}, "
                + $"задержка перед REGISTER {_settings.PortKnock.ToSequence().EstimatedDuration.TotalSeconds:0.#} с");
        }

        _agent = new SipUserAgent(
            sipAccount,
            new DigestAuthentication.Credentials(sipAccount.EffectiveAuthUsername, password),
            _transport,
            pathOpener: _knocker)
        {
            ScreenIncoming = Screen,
        };

        // Тракт поднимается на настройках оператора, а не на значениях по
        // умолчанию.
        //
        // Здесь стоял `new VoiceAudioConfiguration()` — пустая конфигурация, —
        // и это означало, что выбранные в настройках микрофон и динамик не
        // доезжали до звука вовсе: тракт всегда открывал системные устройства
        // «для связи». На машине, где системный микрофон — веб-камера или
        // отключённый вход, оператора не слышал никто, а в настройках при этом
        // была выбрана правильная гарнитура. Туда же уходили и переключатели
        // обработки голоса: они сохранялись и ни на что не влияли.
        var audio = AudioConfiguration();

        _bus = new VoiceAudioBus(_audio.CreateEngine(audio), _audio.CreateEngine);

        _lines = new LineController(new SipUserAgentSignaling(_agent), _log)
        {
            IsMicrophoneMuted = _settings.Audio.MicrophoneMuted,
        };

        // Повторные INVITE сервера — в медиа линии. До 1 октября 2026 этой
        // строки не было: SipCore отвечал прежним SDP, а звук продолжал идти
        // на прежний адрес при любом переезде медиа (см. AnswerRemoteReoffer).
        _agent.SetMediaRenegotiator(AnswerRemoteReofferAsync);

        _running = new CancellationTokenSource();
        _pump = Task.Run(() => PumpAsync(_agent, _running.Token));

        _panel.Registration = RegistrationState.Registering;
        _panel.Trouble = null;

        await _agent.StartAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Как проверять сертификат сервера.
    /// </summary>
    ///
    /// <remarks>
    /// Порядок разбора значим: «принимать любой» перекрывает пиннинг, а не
    /// дополняет его. Иначе прописанный отпечаток создавал бы видимость защиты
    /// там, где включено «принимать любой», — а это ровно та ошибка, ради
    /// которой панель этим полем и управляет.
    ///
    /// Пустая настройка отпечатка даёт системную проверку. Это умолчание, и оно
    /// же единственный правильный режим для боя: режим, который надо не забыть
    /// включить, однажды забудут.
    /// </remarks>
    private static SipTlsTrust TrustOf(PbxSettings pbx)
    {
        if (pbx.AcceptsAnyTlsCertificate)
        {
            return new SipTlsTrust.AcceptAnyCertificateInsecurely();
        }

        var fingerprints = pbx.PinnedCertificateFingerprint
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return fingerprints.Count > 0
            ? new SipTlsTrust.PinnedCertificateSha256(fingerprints)
            : new SipTlsTrust.System();
    }

    /// <summary>Снимает регистрацию и отпускает всё, что держит.</summary>
    public async Task DisconnectAsync()
    {
        Interlocked.Increment(ref _connectionRequest);
        await _connection.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_agent is not null)
            {
                ShowStatus(StatusSlot.Connection, "StatusDisconnecting", "clock");
            }

            await DisconnectCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            // Полное отключение — состояние без статуса: его несёт серая точка.
            ClearStatus(StatusSlot.Connection);
            _connection.Release();
        }
    }

    private async Task DisconnectCoreAsync()
    {
        foreach (var callId in _mediaStarts.Keys) { CancelMediaStart(callId); }
        if (_agent is null)
        {
            return;
        }

        // Порядок обратный подъёму: сначала разговоры, потом регистрация,
        // потом сокет. Снятая раньше разговоров регистрация оставляет сервер с
        // диалогами, о которых он думает, что они живы.
        if (_lines is not null)
        {
            await _lines.HangUpAllAsync().ConfigureAwait(true);
        }

        if (_running is not null)
        {
            await _running.CancelAsync().ConfigureAwait(true);
        }

        await _agent.StopAsync().ConfigureAwait(true);

        if (_pump is not null)
        {
            await _pump.ConfigureAwait(true);
        }

        _agent.Dispose();
        _transport?.Dispose();
        _knocker?.Dispose();
        _bus?.Dispose();
        _running?.Dispose();

        _agent = null;
        _transport = null;
        _knocker = null;
        _bus = null;
        _lines = null;
        _running = null;
        _pump = null;

        _panel.Registration = RegistrationState.Idle;
        _panel.CanPlaceCall = false;
        SyncLines();

        // Насос к этому месту уже остановлен, и событие «снята» от агента
        // могло не дойти до Apply: снятие пишем сами. Повтор не страшен —
        // журнал пишет только переход из «зарегистрирован».
        ClientEventLog.Shared.NoteRegistration(
            new ClientEventLog.RegistrationSummary.Unregistered(ByOperator: _panel.IsOfflineByChoice));
    }

    /// <summary>Звонит по набранному номеру.</summary>
    public async Task PlaceCallAsync(string number)
    {
        number = number.Trim();
        if (_agent is null || _bus is null || _lines is null || number.Length == 0)
        {
            return;
        }

        // До всего, что может открыть устройство: гудков, ранних медиа, ответа.
        _incoming.DismissNotice();
        AbortSelfTestForCall("исходящий звонок");

        // Адрес для SDP берётся у агента, а не у сокета: это тот же адрес, что
        // в Contact, то есть внешний, сообщённый сервером в received. Локальный
        // адрес за NAT даст установленный звонок без звука — самую дорогую в
        // разборе неисправность из всех возможных.
        if (_agent.MediaAddress is not string mediaAddress)
        {
            Trouble("TroubleNoMediaAddress", opensSettings: false);
            return;
        }

        // Порт — на том же локальном адресе, что и SIP: иначе маршрут для RTP
        // Windows выбирает заново, и VPN с маршрутом до АТС уводит звук мимо
        // адреса, объявленного в SDP.
        (SessionDescription offer, RtpPortReservation reservation) = MediaSession.MakeOffer(
            mediaAddress,
            bindAddress: _agent.LocalSignalingAddress);
        SipOutgoingCall call = _agent.PlaceCall(number, offer.EncodedData());

        var record = new CallRecord
        {
            CallId = call.CallId,
            Direction = CallDirection.Outgoing,
            Number = number,
            ProfileId = _settings.Account.ProfileId,
            SipLogin = _settings.Account.Username,
        };

        // Запись заводится в момент начала звонка, а не в конце: так она
        // переживает принудительное завершение приложения, а оно посреди
        // разговора вполне реально.
        _history.Begin(record);
        _records[call.CallId] = record;
        ClientEventLog.Shared.CallStarted(call.CallId, incoming: false, record.Number, record.DisplayName);
        _ = MediaLifetime(call.CallId);

        // Панель узнаёт о вызове сейчас, а не по «ответили»: до этой строки она
        // выглядела свободной всё время гудков, и «Позвонить» нажималась
        // повторно, заводя второй вызов поверх первого.
        _pendingCallId = call.CallId;
        _panel.PendingNumber = number;
        _panel.CallStatus = Strings.Get("CallStatusDialing");

        await ConfirmHistoryAsync(call.CallId).ConfigureAwait(true);
        _ = Task.Run(() => FollowCallAsync(call, offer, reservation, number));
    }

    /// <summary>Показывает входящий вызов оператору.</summary>
    ///
    /// <remarks>
    /// Запись истории заводится здесь, до всякого решения: непринятый вызов —
    /// это тоже событие смены, и пропущенный лид обязан остаться в истории,
    /// даже если приложение до конца разговора не дожило.
    ///
    /// Второй вызов, пришедший поверх показанного окна, отклоняется с 486:
    /// два окна входящего на экране — это выбор, которого оператор не делал, и
    /// оба лида в нём теряются одинаково.
    /// </remarks>
    private void Offer(SipIncomingCall call)
    {
        if (_agent is { } agent && IsCallActive && ShouldRejectDuringAudioRecovery(
            _settings.Audio.RejectIncomingDuringAudioRecovery, _audioRecoveryStartedAt, Environment.TickCount64))
        {
            _ = agent.RejectIncomingCallAsync(call.CallId, status: 486);
            _log($"входящий от {call.DisplayNumber}: 486, пока восстанавливается звук");
            return;
        }

        _incoming.DismissNotice();
        if (_agent is null || _bus is null || _lines is null || _incoming.IsVisible)
        {
            _ = _agent?.RejectIncomingCallAsync(call.CallId);
            _log($"входящий от {call.DisplayNumber} отклонён: показывать его некуда");
            return;
        }

        var subject = IncomingCallSubject.Classify(
            call.CallerNumber,
            call.CallerName,
            call.RequestsAutoAnswer,
            _settings.Account.Username,
            _settings.IncomingCall.MasksMobileNumbers);

        var record = new CallRecord
        {
            CallId = call.CallId,
            Direction = CallDirection.Incoming,
            Number = call.CallerNumber,
            DisplayName = call.CallerName,
            ProfileId = _settings.Account.ProfileId,
            SipLogin = _settings.Account.Username,
            WasDistribution = subject.Kind is IncomingCallKind.Queue,
        };

        _history.Begin(record);
        _records[call.CallId] = record;
        ClientEventLog.Shared.CallStarted(call.CallId, incoming: true, record.Number, record.DisplayName, record.WasDistribution);

        // Следим за завершением и при автоподъёме: его ветка ниже выходит
        // без окна. Иначе BYE/CANCEL закрывает SIP-диалог, но линия, звук
        // и запись истории остаются живыми, а повторный отбой уже бесполезен.
        _ = Task.Run(() => FollowIncomingAsync(call));

        // Общий фильтр идёт раньше автоперевода. Подпись линии АТС не отключает фильтр.
        var silent = false;
        if (subject.CanFilter(call.RequestsAutoAnswer))
        {
            if (_settings.CallFilter.IsActiveFor(_settings.Panel.PresetID)
                && CallRules.Filter(_settings.CallFilter.ToRules(), call.CallerNumber, DateTimeOffset.Now) is { } rule)
            {
                if (rule.Action is CallFilterAction.Silent)
                {
                    silent = true;
                    _log($"входящий от {call.DisplayNumber}: фильтр — без звука");
                }
                else
                {
                    _ = FilterOutAsync(call, rule.Action);
                    return;
                }
            }
        }

        if (subject.Kind is IncomingCallKind.Caller)
        {
            if (!IsCallActive
                && _settings.AutoTransfer.IsEnabled
                && CallRules.TransferTarget(_settings.AutoTransfer.ToRules(), call.CallerNumber) is { } target)
            {
                _log($"входящий от {call.DisplayNumber}: автоперевод на {target}");
                _sounds.StopRingback();
                _ = AnswerAndTransferAsync(call, target);
                return;
            }
        }

        // Автоподъём (с 0.1.61, как на macOS): режим разрешает — трубка
        // снимается сразу, без мелодии и окна входящего. Не поверх идущего
        // разговора: там снятие трубки поставило бы собеседника на удержание
        // без ведома оператора — такой вызов идёт обычным окном.
        if (!IsCallActive
            && _settings.IncomingCall.ShouldAutoAnswer(call.AsksForAutoAnswer, call.CallerNumber))
        {
            _log($"входящий от {call.DisplayNumber}: автоподъём ({_settings.IncomingCall.AutoAnswer})");
            _sounds.StopRingback();
            // Снятая без человека трубка обязана быть видна: панель выходит
            // вперёд, иначе разговор шёл молча под CRM, и оператор о нём не знал.
            Answered?.Invoke();
            _ = AnswerAsync(call);
            return;
        }

        // Гудки исходящего — до рингтона: плеер служебных звуков один, и пока
        // в нём играли гудки, рингтон входящего не начинался вовсе. Вернутся
        // они сами, когда окно уберут (сверка линий → UpdatePreAnswerAudio).
        _sounds.StopRingback();

        // Рингтон открывает устройство следующей строкой — проверка уходит до него.
        AbortSelfTestForCall("входящий звонок");

        _ringingWindowCallId = call.CallId;
        _incoming.Show(
            subject,
            _settings.IncomingCall.ToPolicy(),
            onAnswer: () =>
            {
                // Принятый вызов — сразу главное окно: громкость, удержание и
                // «Завершить» там, а панель могли закрыть или свернуть.
                _ringingWindowCallId = null;
                Answered?.Invoke();
                _ = AnswerAsync(call);
            },
            onDecline: () =>
            {
                _ringingWindowCallId = null;
                _ = DeclineAsync(call);
            },
            silent);
    }

    /// <summary>Неизменяемый снимок фильтра для потока приёма SIP.</summary>
    private sealed record CallScreen(IReadOnlyList<CallFilterRule> Rules, string OwnNumber);

    private volatile CallScreen? _screen;

    private void RefreshScreen()
        => _screen = _settings.CallFilter.IsActiveFor(_settings.Panel.PresetID)
            ? new CallScreen(_settings.CallFilter.ToRules(), _settings.Account.Username)
            : null;

    /// <summary>
    /// Отказ спаму прямо в агенте: до того как вызов заведён, без потока окна.
    /// </summary>
    ///
    /// <remarks>
    /// Так отсечённый вызов не занимает линию ни на миг: настоящий вызов,
    /// пришедший следом, не получит «занято», а менеджер не увидит ничего —
    /// ни карточки, ни звонка, ни закрывшегося окна обновления. «Без звука»
    /// здесь не решается: такой вызов карточку показывает.
    /// </remarks>
    private int? Screen(SipInboundScreening offer)
    {
        if (_screen is not { } screen
            || !IncomingCallSubject.Classify(offer.CallerNumber, offer.CallerName, offer.RequestsAutoAnswer, screen.OwnNumber, false)
                .CanFilter(offer.RequestsAutoAnswer))
        {
            return null;
        }

        return CallRules.Filter(screen.Rules, offer.CallerNumber, DateTimeOffset.Now)?.Action switch
        {
            CallFilterAction.Reject => 486,
            CallFilterAction.Skip => 480,
            _ => null,
        };
    }

    /// <summary>Отсечённый агентом вызов — в историю, где он ляжет в стопку дня.</summary>
    private void RecordScreened(SipUserAgentEvent.IncomingScreened screened)
    {
        var record = new CallRecord
        {
            CallId = screened.CallId,
            Direction = CallDirection.Incoming,
            Number = screened.CallerNumber,
            DisplayName = screened.CallerName,
            ProfileId = _settings.Account.ProfileId,
            SipLogin = _settings.Account.Username,
        };

        var reason = screened.Status == 480 ? "отфильтрован: не показан" : "отфильтрован: отклонён";
        _history.Begin(record);
        _history.Finish(record.Id, reason, CallOutcome.Filtered);
        ClientEventLog.Shared.CallStarted(screened.CallId, incoming: true, record.Number, record.DisplayName, false);
        ClientEventLog.Shared.CallFinished(screened.CallId, reason, failed: false);
        _log($"входящий от {screened.CallerNumber}: фильтр — {screened.Status}, менеджер не видел");
    }

    /// <summary>Отказ по общему фильтру: 486 — «занято», 480 — очередь сразу идёт дальше.</summary>
    private async Task FilterOutAsync(SipIncomingCall call, CallFilterAction action)
    {
        if (_agent is not SipUserAgent agent)
        {
            return;
        }

        var (status, reason) = action is CallFilterAction.Skip
            ? (480, "отфильтрован: не показан")
            : (486, "отфильтрован: отклонён");
        _log($"входящий от {call.DisplayNumber}: фильтр — {status}");
        await agent.RejectIncomingCallAsync(call.CallId, status).ConfigureAwait(true);

        if (_records.Remove(call.CallId, out var record))
        {
            _history.Finish(record.Id, reason, CallOutcome.Filtered);
            ClientEventLog.Shared.CallFinished(call.CallId, reason, failed: false);
        }
    }

    /// <summary>Автоперевод: трубка снимается и вызов сразу переводится вслепую.</summary>
    ///
    /// <remarks>
    /// Не удался перевод — вызов остаётся у оператора, и панель выходит
    /// вперёд: снятая без человека трубка обязана быть видна.
    /// </remarks>
    private async Task AnswerAndTransferAsync(SipIncomingCall call, string target)
    {
        await AnswerAsync(call).ConfigureAwait(true);
        if (_lines is not LineController lines || !_records.TryGetValue(call.CallId, out var record))
        {
            return;
        }

        var result = await Task.Run(() => lines.TransferAsync(call.CallId, target)).ConfigureAwait(true);
        if (result.Succeeded)
        {
            _history.MarkTransferred(record.Id);
            _log($"автоперевод на {target} выполнен");
        }
        else
        {
            _log($"автоперевод на {target} не удался: {result.Reason}");
            Answered?.Invoke();
        }

        SyncLines();
    }

    /// <summary>Принимает вызов: 200 OK с нашим SDP и подъём медиа.</summary>
    ///
    /// <remarks>
    /// Порядок из оригинала и обязателен: порт занимается и слушает <b>до</b>
    /// 200 OK — Asterisk начинает слать RTP сразу по ответу, не дожидаясь ACK.
    /// </remarks>
    private async Task AnswerAsync(SipIncomingCall call)
    {
        if (!_answering.Add(call.CallId)) { return; }
        try { await AnswerIncomingCoreAsync(call).ConfigureAwait(true); }
        finally { _answering.Remove(call.CallId); }
    }

    private async Task AnswerIncomingCoreAsync(SipIncomingCall call)
    {
        if (_agent is not SipUserAgent agent || _bus is null || _lines is null)
        {
            return;
        }

        var lines = _lines;

        if (agent.MediaAddress is not string mediaAddress)
        {
            // Тот же случай, что на исходящем: локальный адрес за NAT даёт
            // установленный звонок без звука — самую дорогую в разборе
            // неисправность из всех возможных. Лучше вернуть лид в очередь.
            Trouble("TroubleNoMediaAddress", opensSettings: false);
            await agent.RejectIncomingCallAsync(call.CallId).ConfigureAwait(true);
            return;
        }

        SessionDescription answer;
        NegotiatedMedia negotiated;
        RtpPortReservation reservation;

        try
        {
            (answer, negotiated, reservation) = MediaSession.MakeAnswer(
                SdpParser.Parse(call.Offer.Span),
                mediaAddress,
                bindAddress: agent.LocalSignalingAddress);
        }
        catch (Exception failure) when (failure is SdpParseException or SdpNegotiationException)
        {
            // 488 «предложение не подходит» — ровно наш случай, и это не то же
            // самое, что 486: сервер по нему видит, что вызов не подошёл нам, а
            // не что оператор занят.
            _log($"не договорились о медиа на входящем: {failure.Message}");
            await agent.RejectIncomingCallAsync(call.CallId, status: 488).ConfigureAwait(true);
            return;
        }

        var lifetime = MediaLifetime(call.CallId);
        await ConfirmHistoryAsync(call.CallId).ConfigureAwait(true);

        if (!await agent.AnswerIncomingCallAsync(call.CallId, answer.EncodedData()).ConfigureAwait(true))
        {
            CancelMediaStart(call.CallId);
            reservation.Release();
            _log("ответить на входящий не удалось: звонка уже нет");
            return;
        }

        await PersistAnswerBeforeAudioAsync(call.CallId).ConfigureAwait(true);
        try
        {
            lifetime.ThrowIfCancellationRequested();
            var session = OpenSession(call.CallId, negotiated, reservation);

            await session.StartListeningAsync(claimAudio: false, lifetime).ConfigureAwait(true);
            await Task.Run(async () =>
            {
                lifetime.ThrowIfCancellationRequested();
                await AttachAnsweredAudioAsync(lines, call.CallId, session, answer, call.DisplayNumber, lifetime)
                    .ConfigureAwait(false);
                if (lifetime.IsCancellationRequested)
                {
                    await lines.DetachAsync(call.CallId).ConfigureAwait(false);
                }
            }).ConfigureAwait(true);
            lifetime.ThrowIfCancellationRequested();
            WatchMedia(call.CallId, session);
            SyncLines();
            MarkAnsweredCore(call.CallId, confirmedBeforeMedia: true);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            reservation.Release();
            await CloseMediaAsync(call.CallId).ConfigureAwait(true);
        }
        catch (VoiceAudioException failure)
        {
            // Звонок уже принят, а тракта нет: молчать в линию хуже, чем
            // положить трубку и сказать словами, что чинить.
            _log($"тракт не поднялся на входящем: {failure.Message}");
            await CloseMediaAsync(call.CallId).ConfigureAwait(true);
            Trouble("TroubleNoAudio", opensSettings: true);
            await agent.HangUpAsync(call.CallId).ConfigureAwait(true);
        }
    }

    /// <summary>Отклоняет вызов по кнопке оператора.</summary>
    private async Task DeclineAsync(SipIncomingCall call)
    {
        if (_agent is not SipUserAgent agent)
        {
            return;
        }

        // 486, а не 603: при раздаче лидов первое возвращает вызов в очередь
        // следующему агенту, второе завершает его совсем.
        await agent.RejectIncomingCallAsync(call.CallId).ConfigureAwait(true);

        if (_records.TryGetValue(call.CallId, out var record))
        {
            _history.Finish(record.Id, "отклонён оператором", CallOutcome.Declined);
            _records.Remove(call.CallId);
            ClientEventLog.Shared.CallFinished(call.CallId, "отклонён оператором", failed: false);
        }

        IncomingCallEnded?.Invoke();
    }

    /// <summary>Ведёт входящий до конца: отмена звонящим, отбой, завершение.</summary>
    private async Task FollowIncomingAsync(SipIncomingCall call)
    {
        try
        {
            await foreach (var value in call.Events.ConfigureAwait(false))
            {
                switch (value)
                {
                    case SipCallEvent.Failed failure:
                        await CloseIncoming(
                            call.CallId,
                            SipCallErrors.DescribeCallFailure(failure.Status, failure.Reason),
                            CallOutcomes.ForFailure(failure.Status));
                        break;

                    case SipCallEvent.Ended ended:
                        // Пропущенным считается только тот вызов, на который не
                        // успели ответить: у отвеченного исход — сам разговор.
                        await CloseIncoming(
                            call.CallId,
                            ended.Reason,
                            CallOutcome.Missed, ended.WasWithdrawn);
                        break;

                    default:
                        break;
                }
            }
        }
        finally
        {
            // Отбой звучит только у состоявшегося разговора: непринятый
            // входящий кончается вместе со звонком, и второй звук поверх
            // смолкшего рингтона был бы лишним.
            var hadMedia = _sessions.ContainsKey(call.CallId);
            await CloseMediaAsync(call.CallId).ConfigureAwait(false);

            if (hadMedia && !_settings.Audio.MutesSystemSounds)
            {
                _sounds.PlayHangUp(_settings.Audio.OutputDeviceId);
            }

            await _ui.InvokeAsync(SyncLines);
        }
    }

    /// <summary>Убирает окно входящего и закрывает запись истории.</summary>
    private Task CloseIncoming(string callId, string reason, CallOutcome? outcome, bool wasWithdrawn = false)
        => _ui.InvokeAsync(() =>
        {
            CancelMediaStart(callId);
            _records.Remove(callId, out var record);
            bool withdrawn = wasWithdrawn
                && record is { WasDistribution: true, IsAnswered: false };
            var wasRinging = _ringingWindowCallId == callId;
            if (wasRinging)
            {
                _ringingWindowCallId = null;
                if (withdrawn)
                {
                    _incoming.ShowWithdrawn();
                }
                else
                {
                    _incoming.Hide();
                }
            }

            if (record is not null)
            {
                _history.Finish(record.Id, reason, withdrawn ? CallOutcome.Withdrawn
                    : outcome == CallOutcome.Missed && record.IsAnswered ? null : outcome);
            }

            ClientEventLog.Shared.CallFinished(callId, reason, failed: outcome is CallOutcome.Failed);
            SyncLines();
            if (wasRinging)
            {
                IncomingCallEnded?.Invoke();
            }
        });

    /// <summary>Кладёт трубку на активной линии.</summary>
    public async Task HangUpAsync()
    {
        if (_agent is null)
        {
            return;
        }

        // Сперва неотвеченный исходящий: линии у него ещё нет, и по
        // `ActiveCallId` его не найти — а «Завершить» во время гудков нажимают
        // чаще, чем в разговоре.
        if (_pendingCallId is string pending)
        {
            CancelMediaStart(pending);
            await _agent.HangUpAsync(pending).ConfigureAwait(true);
            return;
        }

        if (_panel.ActiveLine?.CallId is string callId)
        {
            CancelMediaStart(callId);
            await _agent.HangUpAsync(callId).ConfigureAwait(true);
        }
    }

    public async Task ToggleHoldAsync()
    {
        if (_lines?.ActiveCallId is not string callId)
        {
            return;
        }

        if (_audioRecoveryHold is { } recovery && recovery.CallId == callId)
        {
            if (recovery.Pending)
            {
                return;
            }

            // Дальше удержанием распоряжается оператор.
            _audioRecoveryHold = null;
        }

        try
        {
            await _lines.HoldAsync(callId, !_panel.IsOnHold).ConfigureAwait(true);
        }
        finally
        {
            // И при отказе: кнопка уже переключилась от щелчка, и вернуть её
            // может только сверка с линиями.
            SyncLines();
        }
    }

    /// <summary>Настройки звука оператора в том виде, в каком их понимает тракт.</summary>
    ///
    /// <remarks>
    /// Читается заново на каждый подъём тракта: устройства меняют между
    /// звонками, и запомненная конфигурация означала бы, что выбор гарнитуры
    /// вступает в силу только после перезапуска программы.
    /// </remarks>
    public VoiceAudioConfiguration AudioConfiguration() => new()
    {
        InputDeviceId = _settings.Audio.InputDeviceId,
        OutputDeviceId = _settings.Audio.OutputDeviceId,
        AutomaticGainControl = _settings.Audio.AutomaticGainControl,
        NoiseSuppression = _settings.Audio.NoiseSuppression,
        BackgroundVoiceSuppression = _settings.Audio.BackgroundVoiceSuppression,
        ReleasesDeviceWhenIdle = _settings.Audio.ReleasesDeviceWhenIdle,
        MicrophoneGain = (float)_settings.Audio.MicrophoneGain,
        PlaybackVolume = (float)_settings.Audio.PlaybackVolume,
        ReceiveGainControl = _settings.Audio.ReceiveGainControl,
        WindowsProcessing = _settings.Audio.WindowsProcessing,
    };

    /// <summary>
    /// Глушит или включает микрофон — в звонке и вне его. Вне звонка флаг
    /// ложится в настройки, и следующая линия поднимается уже заглушённой.
    /// </summary>
    public void ToggleMicrophone()
    {
        _settings.Audio.MicrophoneMuted = !_settings.Audio.MicrophoneMuted;
        if (_lines is not null)
        {
            _lines.IsMicrophoneMuted = _settings.Audio.MicrophoneMuted;
        }

        _panel.IsMicrophoneMuted = _settings.Audio.MicrophoneMuted;
    }

    /// <summary>Отправляет тоны макроса в линию.</summary>
    public async Task SendMacroAsync(MacroViewModel macro)
    {
        if (_lines is null || macro.Tones.Length == 0)
        {
            return;
        }

        macro.IsBusy = true;
        try
        {
            var outcome = await _lines.SendDtmfAsync(new DtmfSequence(macro.Tones)).ConfigureAwait(true);
            if (outcome is not DtmfOutcome.Sent)
            {
                _log($"макрос «{macro.Title}» не ушёл: {outcome}");
            }
        }
        finally
        {
            macro.IsBusy = false;
        }
    }

    /// <summary>Собирает конференцию серверным кодом.</summary>
    ///
    /// <remarks>
    /// Кодом из настроек, а не догадкой: у каждой установки Asterisk он свой.
    /// Пустой код означает, что кнопка не работает, — и это честнее, чем
    /// послать наугад то, что сервер поймёт как что-то другое.
    /// </remarks>
    public async Task StartConferenceAsync()
    {
        var code = _settings.Pbx.ConferenceFeatureCode;
        if (_lines is null || code.Length == 0)
        {
            _log("конференция: код не задан в «Управлении»");
            return;
        }

        var outcome = await _lines.SendConferenceCodeAsync(code).ConfigureAwait(true);
        _panel.IsConferenceStarted = outcome is DtmfOutcome.Sent;

        // Собирает комнату АТС, и о том, собрала ли, она не сообщает: в журнале
        // остаётся только то, что код ушёл. Без этой строки «нажал конференцию —
        // ничего» не отличить от «код не ушёл».
        _log($"конференция: код {code} — {outcome}");
    }

    /// <summary>Переводит активную линию на другой номер.</summary>
    public async Task TransferAsync(string target)
    {
        if (_lines?.ActiveCallId is not string callId || target.Trim().Length == 0)
        {
            return;
        }

        _panel.IsTransferring = true;
        try
        {
            var result = await _lines.TransferAsync(callId, target.Trim()).ConfigureAwait(true);
            if (result.Succeeded)
            {
                _panel.CancelTransferEntry();

                if (_records.TryGetValue(callId, out var record))
                {
                    _history.MarkTransferred(record.Id);
                }
            }
            else
            {
                _log($"перевод не удался: {result.Reason}");
            }
        }
        finally
        {
            _panel.IsTransferring = false;
            SyncLines();
        }
    }

    /// <summary>Читает события агента и переводит их в состояние панели.</summary>
    private async Task PumpAsync(SipUserAgent agent, CancellationToken token)
    {
        long reportedDrops = 0;
        try
        {
            await foreach (var value in agent.Events.WithCancellation(token).ConfigureAwait(false))
            {
                var drops = agent.DroppedDiagnosticEvents;
                if (drops != reportedDrops)
                {
                    _log($"SIP: пропущено диагностических событий {drops}; очередь управления звонками сохранена");
                    reportedDrops = drops;
                }
                switch (value)
                {
                    case SipUserAgentEvent.Registration registration:
                        await _ui.InvokeAsync(() => Apply(registration.State));
                        break;

                    case SipUserAgentEvent.Log log:
                        // Отладочный уровень — только с трассой SIP. Без неё он
                        // был девятью десятыми журнала: keep-alive каждые 25 с и
                        // OPTIONS раз в минуту, круглые сутки, — а разбирать
                        // звонок в этой толще было труднее, чем без неё.
                        if (log.Level is not SipLogLevel.Debug || _settings.Maintenance.LogsSipTrace)
                        {
                            _log($"[{log.Level}] {log.Message}");
                        }

                        // В журнал машины — только ошибки, и мимо выключателя
                        // файла: Spark должен видеть беду и на машине, где
                        // журнал приложения не ведут.
                        if (log.Level is SipLogLevel.Error)
                        {
                            ClientEventLog.Shared.NoteError(log.Message);
                        }

                        break;

                    case SipUserAgentEvent.IncomingScreened screened:
                        await _ui.InvokeAsync(() => RecordScreened(screened));
                        break;

                    case SipUserAgentEvent.IncomingCall incoming:
                        await _ui.InvokeAsync(() => Offer(incoming.Call));
                        break;

                    case SipUserAgentEvent.ChannelClosed closed:
                        await _ui.InvokeAsync(() => Trouble("TroubleChannelClosed", opensSettings: false));
                        _log($"канал закрыт: {closed.Reason}");
                        _ = RecoverClosedChannelAsync(agent, token);
                        break;

                    default:
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Обычный выход: регистрацию снимают, поток событий закрывают.
        }
    }

    /// <summary>Повторно открыть неожиданно закрытый канал, если агент ещё актуален.</summary>
    private async Task RecoverClosedChannelAsync(SipUserAgent agent, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            await _ui.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested && !_disposed && ReferenceEquals(_agent, agent) && _connection.CurrentCount != 0)
                {
                    RecoverConnection?.Invoke();
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Старый агент уже заменён или приложение закрывается.
        }
    }

    /// <summary>Ведёт один исходящий звонок от набора до отбоя.</summary>
    private async Task FollowCallAsync(
        SipOutgoingCall call,
        SessionDescription offer,
        RtpPortReservation reservation,
        string number)
    {
        MediaSession? session = null;
        Task mediaWork = Task.CompletedTask;
        try
        {
            await foreach (var value in call.Events.ConfigureAwait(false))
            {
                switch (value)
                {
                    case SipCallEvent.Answered response:
                        await PersistAnswerBeforeAudioAsync(call.CallId).ConfigureAwait(false);
                        lock (_preAnswerGate)
                        {
                            _ringbackWanted = false;
                        }

                        _sounds.StopRingback();
                        mediaWork = CompleteOutgoingAudioAsync(call.CallId, response, offer, reservation, number, mediaWork);
                        break;

                    // «Звонит». Прежде это событие попадало в `default` и
                    // терялось, а оно единственное, по которому видно, что
                    // вызов пошёл. Звука оно само не решает: что слышно,
                    // говорят два события ниже.
                    case SipCallEvent.State { Value: SipCallState.Ringing }:
                        await _ui.InvokeAsync(
                            () => _panel.CallStatus = Strings.Get("CallStatusRinging"));
                        break;

                    // 180 без SDP: станция гудков не даст, играем сами.
                    // Тишина после «Позвонить» читается как несостоявшийся
                    // звонок, и оператор кладёт трубку раньше, чем на той
                    // стороне подойдут.
                    case SipCallEvent.LocalRingback:
                        lock (_preAnswerGate)
                        {
                            _ringbackWanted = true;
                        }

                        await _ui.InvokeAsync(UpdatePreAnswerAudio);
                        break;

                    // 18x с SDP: станция играет сама — гудки, IVR,
                    // «абонент недоступен». Поток поднимается сразу, с
                    // заглушённым микрофоном.
                    case SipCallEvent.EarlyMedia progress:
                        mediaWork = CompleteEarlyAudioAsync(mediaWork, call.CallId, async lifetime =>
                        {
                            session = await FollowEarlyMediaAsync(progress, offer, reservation, call.CallId, session, lifetime)
                                .ConfigureAwait(false);
                            await _ui.InvokeAsync(() =>
                            {
                                if (!lifetime.IsCancellationRequested)
                                {
                                    UpdatePreAnswerAudio();
                                }
                            });
                        });
                        break;

                    case SipCallEvent.Failed failure:
                        await Finish(
                            call.CallId,
                            SipCallErrors.DescribeCallFailure(failure.Status, failure.Reason),
                            CallOutcomes.ForFailure(failure.Status));
                        break;

                    case SipCallEvent.Ended ended:
                        await Finish(call.CallId, ended.Reason, outcome: null);
                        break;

                    default:
                        break;
                }
            }
        }
        finally
        {
            // Второй раз за тот же вызов — намеренно: сюда приходят и отбой, и
            // отказ, и обрыв потока событий, и после любого из них гудки
            // обязаны замолчать. Снятие тишины ничего не стоит.
            lock (_preAnswerGate)
            {
                _ringbackWanted = false;
                _earlySession = null;
                _earlyAudioFailed = false;
            }

            _sounds.StopRingback();

            CancelMediaStart(call.CallId);
            await CloseMediaAsync(call.CallId).ConfigureAwait(false);
            reservation.Release();

            // Звук отбоя — после снятия тракта, а не до: иначе он лёг бы
            // поверх последнего слова собеседника.
            if (!_settings.Audio.MutesSystemSounds)
            {
                _sounds.PlayHangUp(_settings.Audio.OutputDeviceId);
            }

            await _ui.InvokeAsync(SyncLines);
        }
    }

    private Task CompleteEarlyAudioAsync(Task previous, string callId, Func<CancellationToken, Task> start)
    {
        if (!_mediaStarts.TryGetValue(callId, out var work)) { return Task.CompletedTask; }
        var lifetime = work.Token;
        return Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                lifetime.ThrowIfCancellationRequested();
                await start(lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                await CloseMediaAsync(callId).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is VoiceAudioException or ObjectDisposedException or InvalidOperationException)
            {
                _log($"ранние медиа {callId}: запуск не завершён: {failure}");
            }
        });
    }

    private Task CompleteOutgoingAudioAsync(string callId, SipCallEvent.Answered response,
        SessionDescription offer, RtpPortReservation reservation, string number, Task previous)
    {
        if (!_mediaStarts.TryGetValue(callId, out var work)) { return Task.CompletedTask; }
        var lifetime = work.Token;
        var agent = _agent;
        return Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                lifetime.ThrowIfCancellationRequested();
                MediaSession? early;
                lock (_preAnswerGate)
                {
                    lifetime.ThrowIfCancellationRequested();
                    early = _earlySession;
                    _earlySession = null;
                    _earlyAudioFailed = false;
                }
                var session = early is not null
                    ? await ContinueEarlyMediaAsync(early, response, offer, callId, number, lifetime).ConfigureAwait(false)
                    : await OpenMediaAsync(response, offer, reservation, callId, number).ConfigureAwait(false);
                lifetime.ThrowIfCancellationRequested();
                if (session is null)
                {
                    if (agent is not null) { await agent.HangUpAsync(callId).ConfigureAwait(false); }
                    return;
                }
                await _ui.InvokeAsync(() =>
                {
                    if (lifetime.IsCancellationRequested) { return; }
                    ClearPending(callId);
                    SyncLines();
                    MarkAnsweredCore(callId, confirmedBeforeMedia: true);
                });
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                await CloseMediaAsync(callId).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is VoiceAudioException or ObjectDisposedException or InvalidOperationException)
            {
                _log($"исходящий {callId}: запуск медиа не завершён: {failure}");
                if (!lifetime.IsCancellationRequested && agent is not null)
                {
                    await agent.HangUpAsync(callId).ConfigureAwait(false);
                }
                await CloseMediaAsync(callId).ConfigureAwait(false);
            }
        });
    }

    private async Task AttachAnsweredAudioAsync(LineController lines, string callId, MediaSession session,
        SessionDescription local, string number, CancellationToken lifetime)
    {
        var media = new MediaSessionLine(session, local)
        {
            OnInitialAudioFailure = failure => _log($"звук звонка {callId}: {failure.Message}"),
        };
        bool attached = await lines.AttachAsync(callId, media, number).ConfigureAwait(false);
        if (attached && !session.OwnsAudio && !lifetime.IsCancellationRequested)
        {
            _ = RecoverAnsweredAudioAsync(lines, callId, session, lifetime);
        }
    }

    private async Task RecoverAnsweredAudioAsync(LineController lines, string callId, MediaSession session,
        CancellationToken lifetime)
    {
        const string reason = "восстановление звука принятого звонка";
        try
        {
            for (int attempt = 1; !session.OwnsAudio; attempt++)
            {
                await _ui.InvokeAsync(() =>
                {
                    if (!lifetime.IsCancellationRequested && lines.ActiveCallId == callId)
                    {
                        var restarting = new VoiceAudioEvent.Restarting(reason, attempt);
                        ShowAudioStatus(restarting);
                        HandleAudioRecoveryHold(callId, restarting);
                    }
                }).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3), lifetime).ConfigureAwait(false);
                if (await Task.Run(() => lines.TryRecoverActiveAudio(callId), lifetime).ConfigureAwait(false))
                {
                    break;
                }
            }

            await _ui.InvokeAsync(() =>
            {
                if (!lifetime.IsCancellationRequested)
                {
                    var restarted = new VoiceAudioEvent.Restarted(reason);
                    ShowAudioStatus(restarted);
                    HandleAudioRecoveryHold(callId, restarted);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or VoiceAudioException)
        {
            _log($"восстановление звука звонка {callId}: {error.Message}");
        }
    }

    /// <summary>Поднимает медиа по ответу сервера и заводит линию.</summary>
    private async Task<MediaSession?> OpenMediaAsync(
        SipCallEvent.Answered response,
        SessionDescription offer,
        RtpPortReservation reservation,
        string callId,
        string number)
    {
        if (!_mediaStarts.TryGetValue(callId, out var work)) { return null; }
        var lifetime = work.Token;
        var lines = _lines!;
        try
        {
            var answer = SdpParser.Parse(response.Body.Span);
            var negotiated = SdpNegotiator.ResolveAnswer(answer, offer);

            var session = OpenSession(callId, negotiated, reservation);

            await session.StartListeningAsync(claimAudio: false, lifetime).ConfigureAwait(false);
            lifetime.ThrowIfCancellationRequested();
            await AttachAnsweredAudioAsync(lines, callId, session, offer, number, lifetime).ConfigureAwait(false);
            lifetime.ThrowIfCancellationRequested();

            // Станция может ответить сразу на удержании (a=sendonly): тогда
            // микрофон молчит, даже если кнопку никто не нажимал.
            lines.ApplyRemoteMedia(callId, negotiated);

            WatchMedia(callId, session);
            return session;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            await CloseMediaAsync(callId).ConfigureAwait(false);
            return null;
        }
        catch (Exception failure) when (failure is SdpParseException or SdpNegotiationException)
        {
            _log($"не договорились о медиа: {failure.Message}");
        }
        catch (VoiceAudioException failure)
        {
            // Звуковая карта — единственное, чего у машины может не быть вовсе.
            // Сигнализация при этом жива, поэтому звонок надо положить, а не
            // бросить: иначе линия останется занятой до таймаута сервера.
            _log($"тракт не поднялся: {failure.Message}");
            await CloseMediaAsync(callId).ConfigureAwait(false);
            await _ui.InvokeAsync(() => Trouble("TroubleNoAudio", opensSettings: true));
        }

        return null;
    }

    /// <summary>
    /// Поднимает поток ранних медиа или уточняет уже поднятый.
    /// </summary>
    ///
    /// <returns>Сессию раннего потока — прежнюю или новую; <c>null</c>, если её нет.</returns>
    ///
    /// <remarks>
    /// Повтор 183 с тем же телом сюда не доходит — его отсеивает SipCore. Сюда
    /// приходит либо первое ранее медиа, либо другое тело: станция сменила адрес,
    /// ключ или кодек. Во втором случае поток перенастраивается на том же
    /// локальном порту, объявленном в нашем предложении, а не пересоздаётся.
    ///
    /// Ничего из этого не роняет вызов. Не разобрался SDP или не поднялся
    /// тракт — оператор останется без гудков станции, но звонок дойдёт до
    /// ответа, и там будет вторая попытка с окончательным SDP.
    /// </remarks>
    private async Task<MediaSession?> FollowEarlyMediaAsync(
        SipCallEvent.EarlyMedia early,
        SessionDescription offer,
        RtpPortReservation reservation,
        string callId,
        MediaSession? current,
        CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        NegotiatedMedia negotiated;
        try
        {
            negotiated = SdpNegotiator.ResolveAnswer(SdpParser.Parse(early.Body.Span), offer);
        }
        catch (Exception failure) when (failure is SdpParseException or SdpNegotiationException)
        {
            _log($"ранние медиа не приняты: {failure.Message}");
            return current;
        }

        if (current is not null)
        {
            try
            {
                var outcome = current.Adopt(negotiated);
                _log($"ранние медиа уточнены ({early.Status}): {outcome}");
            }
            catch (InvalidOperationException failure)
            {
                _log($"ранние медиа не уточнились: {failure.Message}");
            }

            return current;
        }

        var session = OpenSession(callId, negotiated, reservation);

        // Звук сейчас у другой линии — оператор говорит, пока исходящий
        // звонит. Тракт у разговора не отбираем: поток принимается, а в ухо
        // пойдёт, когда та линия кончится (см. UpdatePreAnswerAudio).
        var claimAudio = _lines?.ActiveCallId is null;

        var audioFailed = false;
        try
        {
            await session.StartListeningAsync(claimAudio, lifetime).ConfigureAwait(false);
        }
        catch (VoiceAudioException failure)
        {
            // Поток остаётся: порт объявлен в нашем предложении, и ответ станции
            // придёт на него же. Без звука до ответа звонок жив; на ответе
            // слой линий попробует тракт ещё раз и, если снова откажет,
            // звонок положат со словами, что чинить.
            _log($"тракт не поднялся на ранних медиа: {failure.Message}");
            audioFailed = true;
        }

        lock (_preAnswerGate)
        {
            lifetime.ThrowIfCancellationRequested();
            _earlySession = session;
            _earlyAudioFailed = audioFailed;
        }

        _log($"ранние медиа ({early.Status}): поток поднят, микрофон заглушён"
            + (claimAudio ? string.Empty : ", звук у другой линии"));
        return session;
    }

    /// <summary>
    /// Продолжает ранний поток как разговор: 200 OK пришёл после 183 с SDP.
    /// </summary>
    ///
    /// <remarks>
    /// Поток не пересоздаётся. Ответ с тем же SDP не меняет в нём ничего, другой
    /// адрес или ключи перенастраивают его на том же порту, другой кодек
    /// пересобирает формат — всё это <see cref="MediaSession.Adopt"/>. Пустое
    /// тело при поднятом раннем потоке значит «всё как было».
    ///
    /// Микрофон открывает слой линий, а не этот код: при заведении линии он
    /// сводит кнопку, своё удержание и серверное — о кнопке сессия не знает, и
    /// нажатую во время гудков она бы проигнорировала.
    /// </remarks>
    private async Task<MediaSession?> ContinueEarlyMediaAsync(
        MediaSession early,
        SipCallEvent.Answered response,
        SessionDescription offer,
        string callId,
        string number,
        CancellationToken lifetime)
    {
        var lines = _lines;
        if (lines is null) { return null; }
        try
        {
            lifetime.ThrowIfCancellationRequested();
            var negotiated = early.Negotiated;

            if (!response.Body.IsEmpty)
            {
                negotiated = SdpNegotiator.ResolveAnswer(SdpParser.Parse(response.Body.Span), offer);
                var outcome = early.Adopt(negotiated);
                _log($"ответ продолжает ранний поток: {outcome}");
            }
            else
            {
                _log("ответ без SDP продолжает ранний поток как есть");
            }

            lifetime.ThrowIfCancellationRequested();
            await AttachAnsweredAudioAsync(lines, callId, early, offer, number, lifetime).ConfigureAwait(false);
            lifetime.ThrowIfCancellationRequested();

            if (negotiated is not null)
            {
                lines.ApplyRemoteMedia(callId, negotiated);
            }

            WatchMedia(callId, early);
            return early;
        }
        catch (Exception failure) when (failure is SdpParseException
                                            or SdpNegotiationException
                                            or InvalidOperationException)
        {
            _log($"не договорились о медиа в ответе: {failure.Message}");
        }
        catch (VoiceAudioException failure)
        {
            _log($"тракт не поднялся: {failure.Message}");
            await _ui.InvokeAsync(() => Trouble("TroubleNoAudio", opensSettings: true));
        }

        return null;
    }

    /// <summary>
    /// Сводит, что должно быть слышно до ответа: поток станции, наши гудки или
    /// тишина.
    /// </summary>
    ///
    /// <remarks>
    /// Зовётся на потоке окна — на каждое событие вызова и на каждую сверку
    /// линий. Правило одно на все поводы:
    ///
    /// <list type="bullet">
    ///   <item><description>звук у другой линии (оператор принял входящий, пока
    ///   звонит исходящий) или на экране входящий с рингтоном — молчим;</description></item>
    ///   <item><description>есть ранние медиа — слышен поток станции, наших гудков
    ///   нет;</description></item>
    ///   <item><description>станция прислала 180 без SDP — наши гудки в устройство
    ///   разговора;</description></item>
    ///   <item><description>иначе тишина.</description></item>
    /// </list>
    ///
    /// Настройка звуков клавиш сюда не входит намеренно: гудки — не подсказка
    /// нажатия, а единственный признак того, что вызов идёт.
    /// </remarks>
    private void UpdatePreAnswerAudio()
    {
        bool ringback;
        bool audioFailed;
        MediaSession? early;

        lock (_preAnswerGate)
        {
            ringback = _ringbackWanted;
            early = _earlySession;
            audioFailed = _earlyAudioFailed;
        }

        if (_lines is not null && !_lines.TrySnapshot(out _, out _)) { return; }
        var otherLineActive = _lineSnapshot.Any(line => line.IsActive);

        if (early is not null || !ringback || otherLineActive || _incoming.IsVisible)
        {
            _sounds.StopRingback();
        }
        else
        {
            _sounds.StartRingback(_settings.Audio.OutputDeviceId);
        }

        // Другая линия кончилась, а исходящий всё ещё на ранних медиа — вернуть
        // ему звук. Микрофон при этом остаётся заглушённым. Подъём тракта стоит
        // сотни миллисекунд, поэтому в фоне, а не на потоке окна.
        if (early is not null && !audioFailed && !otherLineActive && !early.OwnsAudio)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    lock (_preAnswerGate)
                    {
                        if (!ReferenceEquals(_earlySession, early))
                        {
                            return;
                        }
                    }

                    early.ResumeListening();
                }
                catch (Exception failure) when (failure is VoiceAudioException or ObjectDisposedException)
                {
                    _log($"ранним медиа звук не вернулся: {failure.Message}");
                }
            });
        }
    }

    /// <summary>Заводит медиа разговора на настройках оператора.</summary>
    ///
    /// <remarks>
    /// Настройки звука передаются сессии, а не только тракту при подъёме
    /// регистрации. До 11 сентября 2026 сессия получала пустую конфигурацию:
    /// шина при каждом захвате перестраивает тракт под конфигурацию
    /// захватившего, и выбранные гарнитура, АРУ, усиление и громкость
    /// затирались умолчаниями на первом же звонке.
    /// </remarks>
    private MediaSession OpenSession(string callId, NegotiatedMedia negotiated, RtpPortReservation reservation)
    {
        var session = new MediaSession(negotiated, reservation, _bus!, AudioConfiguration())
        {
            OnDiagnostic = message => _log($"медиа: {message}"),
            OnTransportFailure = reason =>
            {
                _log($"транспорт медиа: {reason}");
                RecordSupportDiagnostic?.Invoke($"Транспорт медиа: {reason}");
                ShowStatus(StatusSlot.MediaError, "StatusMediaNetworkError", "exclamationmark.triangle",
                    isWarning: true, lifetime: TimeSpan.FromSeconds(6));
            },

            // События тракта: подъём, перезапуск, поломка.
            //
            // Не были подписаны ни к чему, и это стоило выпуска 0.1.1: тракт
            // падал на каждом звонке, докладывал о поломке — и доклад уходил в
            // пустоту. В журнале оставался разговор без единой строки о звуке,
            // а у собеседника тишина без объяснения.
            OnAudioEvent = value =>
            {
                _log($"звук: {value}");
                RecordSupportDiagnostic?.Invoke($"Аудиотракт: {value}");
                OnUi(() =>
                {
                    ShowAudioStatus(value);
                    HandleAudioRecoveryHold(callId, value);
                });
            },
        };

        _sessions[callId] = session;
        return session;
    }

    /// <summary>Отвечает на повторный INVITE сервера медиа нужной линии.</summary>
    ///
    /// <remarks>
    /// Линию приходится подождать. Asterisk присылает повторный INVITE сразу
    /// по ответу — в журнале 1 октября через 13 мс после нашего 200 OK, — а
    /// тракт в это время ещё поднимается, и линия не заведена. 100 Trying уже
    /// ушёл, поэтому три секунды ожидания сервер переносит спокойно. Не
    /// дождались — подтверждаем прежнее описание, как и раньше: разговор от
    /// этого не страдает, а 488 на обновление сессии станция могла бы счесть
    /// поломкой.
    /// </remarks>
    private async Task<ReadOnlyMemory<byte>?> AnswerRemoteReofferAsync(string callId, ReadOnlyMemory<byte> offer)
    {
        for (int waited = 0; waited <= 3000; waited += 50)
        {
            if (_lines is not LineController lines)
            {
                break;
            }

            try
            {
                if (lines.AnswerRemoteReoffer(callId, offer) is RemoteReofferAnswer answer)
                {
                    _log($"сервер пересогласовал медиа: {answer.Outcome}, "
                        + $"{answer.Media.Direction.AttributeName()}, {answer.Media.RemoteAddress}:{answer.Media.RemotePort}"
                        + (answer.Media.IsHeld ? ", удержание станции" : string.Empty));
                    return answer.Answer;
                }
            }
            catch (Exception failure) when (failure is SdpParseException
                                                or SdpNegotiationException
                                                or MediaCodecChangedException
                                                or InvalidOperationException)
            {
                _log($"повторное предложение сервера не принято: {failure.Message}");
                return null;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return ReadOnlyMemory<byte>.Empty;
    }

    /// <summary>Срез звука через пять секунд разговора.</summary>
    ///
    /// <remarks>
    /// Итог при отбое есть и так, но жалоба «не слышно собеседника» приходит
    /// посреди разговора, и оператор кладёт трубку по-разному. Пять секунд —
    /// достаточно, чтобы пакеты пошли и тракт разогрелся; «принято 0» в этой
    /// строке значит, что звук собеседника до машины не дошёл вовсе.
    /// </remarks>
    private void WatchMedia(string callId, MediaSession session)
        => _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (_sessions.TryGetValue(callId, out var current) && ReferenceEquals(current, session))
            {
                _log($"медиа через 5 с: {session.Summary()}");
            }
        });

    /// <summary>Снимает медиа разговора: итог в журнал, линия, сокет, порт.</summary>
    ///
    /// <remarks>
    /// Итог пишется до снятия линии: сняв её, сессия отпускает тракт, и уровни
    /// звука спросить уже не у кого.
    /// </remarks>
    private Task CloseMediaAsync(string callId)
    {
        var lines = _lines;
        return Task.Run(async () =>
        {
            _sessions.TryRemove(callId, out var session);

            if (session is not null)
            {
                _log($"медиа, итог разговора: {session.Summary()}");
            }

            if (lines is not null)
            {
                await lines.DetachAsync(callId).ConfigureAwait(false);
            }

            if (session is not null)
            {
                await session.StopAsync().ConfigureAwait(false);
                session.Dispose();
            }
        });
    }

    private Task Finish(string callId, string reason, CallOutcome? outcome)
        => _ui.InvokeAsync(() =>
        {
            CancelMediaStart(callId);
            if (_records.Remove(callId, out var record))
            {
                _history.Finish(record.Id, reason, outcome);
            }

            ClientEventLog.Shared.CallFinished(callId, reason, failed: outcome is CallOutcome.Failed);
            ClearPending(callId);
            SyncLines();
        });

    /// <summary>Отмечает ответ — и в истории, и в записи, которую держит панель.</summary>
    ///
    /// <remarks>
    /// До 0.1.72 ответ уходил только в базу истории, а запись в памяти
    /// оставалась без времени ответа. По ней панель считает таймер разговора
    /// (<c>SyncLines</c>), и длительности во время разговора не было вовсе;
    /// по ней же статусы отличают разговор от гудков, и «нет звука
    /// собеседника» не срабатывал никогда. Время одно на оба места — то, что
    /// записано в истории, и то, что идёт на панели, обязаны совпадать.
    /// </remarks>
    private async Task ConfirmHistoryAsync(string callId)
    {
        Task<bool>? confirmation = null;
        await _ui.InvokeAsync(() =>
        {
            confirmation = _records.TryGetValue(callId, out var record)
                ? _history.EnsureDurableAsync(record) : _history.FlushAsync();
        }).ConfigureAwait(false);
        if (await confirmation!.ConfigureAwait(false)) { return; }
        const string message = "история: запись вызова не подтверждена; проверьте доступ к диску и history-status.txt";
        _log(message);
        ClientEventLog.Shared.NoteError(message);
    }

    private async Task PersistAnswerBeforeAudioAsync(string callId)
    {
        await _ui.InvokeAsync(() =>
        {
            if (!_records.TryGetValue(callId, out var record)) { return; }
            record.AnsweredAt ??= DateTimeOffset.Now;
            _history.MarkAnswered(record.Id, record.AnsweredAt);
            SyncLines();
        }).ConfigureAwait(false);
        await ConfirmHistoryAsync(callId).ConfigureAwait(false);
    }

    private void MarkAnsweredCore(string callId, bool confirmedBeforeMedia)
    {
        if (!_records.TryGetValue(callId, out var record))
        {
            return;
        }

        var firstAnswer = record.AnsweredAt is null || confirmedBeforeMedia;
        record.AnsweredAt ??= DateTimeOffset.Now;
        if (!confirmedBeforeMedia) { _history.MarkAnswered(record.Id, record.AnsweredAt); }
        ClientEventLog.Shared.CallAnswered(callId);

        // Оба направления приходят сюда уже с поднятым медиа. Повторный
        // ответ, удержание и звонок, который успел завершиться, не сигналят.
        if (firstAnswer
            && _agent?.CallStateOf(callId) is SipCallState.Answered
            && !_settings.Audio.MutesSystemSounds
            && _lineSnapshot.Any(line => line.CallId == callId && line.IsActive))
        {
            _sounds.PlayConnected(_settings.Audio.OutputDeviceId);
        }
    }

    /// <summary>Снимает отметку о неотвеченном исходящем, если она про этот вызов.</summary>
    ///
    /// <remarks>
    /// Со сверкой по номеру вызова, а не безусловно: пока идут гудки одного,
    /// завершиться может другой — например, тот, что оператор только что
    /// положил, — и безусловная очистка стёрла бы состояние живого вызова.
    /// </remarks>
    private void ClearPending(string callId)
    {
        if (_pendingCallId == callId)
        {
            _pendingCallId = null;
            _panel.PendingNumber = null;
        }
    }

    /// <summary>Переводит состояние регистрации в то, что видно на панели.</summary>
    private void Apply(SipRegistrationState state)
    {
        switch (state)
        {
            case SipRegistrationState.Registered:
                ClientEventLog.Shared.NoteRegistration(new ClientEventLog.RegistrationSummary.Registered());
                RecordSupportDiagnostic?.Invoke("SIP: АТС подтвердила регистрацию");
                break;

            case SipRegistrationState.Failed failed:
                ClientEventLog.Shared.NoteRegistration(new ClientEventLog.RegistrationSummary.Failed(failed.Reason, null));
                RecordSupportDiagnostic?.Invoke($"SIP: ошибка регистрации: {failed.Reason}");
                break;

            case SipRegistrationState.Idle:
                ClientEventLog.Shared.NoteRegistration(
                    new ClientEventLog.RegistrationSummary.Unregistered(ByOperator: _panel.IsOfflineByChoice));
                break;

            default:
                break;
        }

        switch (state)
        {
            case SipRegistrationState.Registered:
                _panel.Registration = RegistrationState.Registered;
                _panel.CanPlaceCall = true;
                _panel.Trouble = null;
                _wasRegistered = true;
                _registeringSince = null;
                ClearStatus(StatusSlot.Connection);
                break;

            case SipRegistrationState.Registering:
                _panel.Registration = RegistrationState.Registering;

                // Обновление идущей регистрации — раз в три с половиной
                // минуты и занимает десяток миллисекунд: писать про него
                // нечего. Затянулось — сервер молчит, и это уже новость
                // (см. MonitorTick). Первая регистрация и повтор после отказа
                // — «подключаюсь», если причину не назвали раньше.
                _registeringSince = DateTimeOffset.Now;
                if (!_wasRegistered && !_statuses.ContainsKey(StatusSlot.Connection))
                {
                    ShowStatus(StatusSlot.Connection, "StatusConnecting", "clock");
                }

                break;

            case SipRegistrationState.Unregistering:
                _panel.Registration = RegistrationState.Registering;
                _registeringSince = null;

                // Событие приходит через очередь окна и может опоздать к уже
                // объявленному «подключаюсь» — затирать его нельзя.
                if (!_statuses.ContainsKey(StatusSlot.Connection))
                {
                    ShowStatus(StatusSlot.Connection, "StatusDisconnecting", "clock");
                }

                break;

            case SipRegistrationState.Failed failed:
                _panel.Registration = RegistrationState.Failed;
                _panel.CanPlaceCall = false;
                _wasRegistered = false;
                _registeringSince = null;

                // Отказ говорит беда — у неё причина словами.
                ClearStatus(StatusSlot.Connection);

                // Причина отказа — та, что разобрал SipCore: «неверный пароль»
                // и «сервер не отвечает» чинятся разным, и слот беды обязан их
                // различать. Кода ответа здесь нет намеренно — он в журнале.
                _panel.Trouble = new Trouble(
                    failed.AuthenticationRejected ? Strings.Get("TroubleRegistrationAuth") : failed.Reason,
                    "exclamationmark.triangle",
                    IsFailure: true,
                    OpensSettings: true);
                break;

            default:
                _panel.Registration = RegistrationState.Idle;
                _panel.CanPlaceCall = false;
                _wasRegistered = false;
                _registeringSince = null;
                break;
        }

        _panel.StatusTitle = _settings.Account.Username.Length > 0
            ? _settings.Account.Username
            : "—";

        _panel.StatusLabel = ProfileLabel(_settings);
    }

    /// <summary>Подпись профиля рядом с добавочным.</summary>
    ///
    /// <remarks>
    /// Подпись из ключа — поле «сотрудник» пакета активации, которое ложится в
    /// <c>Account.DisplayName</c>, — а не название предустановки. В 0.1.42–0.1.49
    /// здесь стояло имя предустановки («Менеджер»): оно одно на весь отдел и
    /// не отвечает на вопрос «чей это телефон».
    /// </remarks>
    internal static string? ProfileLabel(AppSettings settings)
    {
        var name = settings.Account.DisplayName.Trim();
        return name.Length > 0 && name != settings.Account.Username ? name : null;
    }

    private bool _syncingLines;
    private bool _linesSyncRequested;

    /// <summary>Переносит линии из слоя линий в панель.</summary>
    private void SyncLines()
    {
        if (_syncingLines)
        {
            _linesSyncRequested = true;
            return;
        }

        _syncingLines = true;
        try
        {
            ApplyLineSnapshot();
        }
        finally
        {
            _syncingLines = false;
            if (_linesSyncRequested)
            {
                _linesSyncRequested = false;
                _ui.Post(SyncLines);
            }
        }
    }

    private void ApplyLineSnapshot()
    {
        var snapshotReady = _lines is null;
        var muted = _settings.Audio.MicrophoneMuted;
        if (_lines is null) { _lineSnapshot = Array.Empty<LineView>(); }
        else if (_lines.TrySnapshot(out var snapshot, out muted))
        {
            _lineSnapshot = snapshot;
            snapshotReady = true;
        }

        var accepted = _records.Values.Where(record => record.AnsweredAt is not null).ToArray();
        var pending = accepted.Where(record => !_lineSnapshot.Any(line => line.CallId == record.CallId)).ToArray();
        var pendingActive = pending.LastOrDefault()?.CallId;
        var visible = _lineSnapshot.Where(line => _records.ContainsKey(line.CallId))
            .Select(line => pendingActive is null ? line : line with { IsActive = false })
            .Concat(pending.Select(record => new LineView(record.CallId, record.Number,
                record.CallId == pendingActive, false, false, ConferenceState.Idle))).ToArray();

        CallLineViewModel? active = null;
        var conference = false;
        for (int index = 0; index < visible.Length; index++)
        {
            var line = visible[index];
            _records.TryGetValue(line.CallId, out var record);

            // Входящий в шапке — тем же правилом, что в окне входящего и в
            // истории: раздача и звонок по сделке словами, мобильный под
            // маской. До 1 октября 2026 здесь стоял номер как есть, и
            // мобильный лида, скрытый в окне входящего, через секунду
            // показывался в панели крупно. Исходящий набрал сам оператор —
            // его номер показывается как есть.
            var subject = record is { Direction: CallDirection.Incoming }
                ? IncomingCallSubject.Classify(
                    record.Number,
                    record.DisplayName,
                    record.WasDistribution,
                    _settings.Account.Username,
                    _settings.IncomingCall.MasksMobileNumbers)
                : null;

            var existing = _panel.Lines.FirstOrDefault(view => view.CallId == line.CallId);
            var view = existing ?? new CallLineViewModel { CallId = line.CallId };
            view.Title = subject?.Headline ?? line.Peer;
            view.SecondaryNumber = subject is null ? line.Peer : subject.SecondaryNumber;
            view.IsActive = line.IsActive;
            view.IsOnHold = line.IsHeldByOperator || line.IsHeldByServer;
            view.ConnectedAt = record?.AnsweredAt;

            view.Status = pending.Any(record => record.CallId == line.CallId)
                ? Strings.Get("StatusAudioStarting")
                : view.IsOnHold
                ? Strings.Get("PanelResume")
                : Strings.Get("CallStatusTalking");

            if (existing is null)
            {
                _panel.Lines.Insert(index, view);
            }
            else
            {
                int currentIndex = _panel.Lines.IndexOf(existing);
                if (currentIndex != index)
                {
                    _panel.Lines.Move(currentIndex, index);
                }
            }

            if (line.IsActive)
            {
                active = view;
                conference = line.Conference is ConferenceState.Sent;
            }
        }

        _panel.ActiveLine = active;
        for (int index = _panel.Lines.Count - 1; index >= visible.Length; index--)
        {
            _panel.Lines.RemoveAt(index);
        }

        // Кнопка конференции — по активной линии, а не флагом на всю панель:
        // до 23 октября 2026 он ставился один раз и не снимался никогда,
        // и «Конференция» горела и после конца разговора, и на следующем звонке.
        _panel.IsConferenceStarted = conference;
        _panel.CallStatus = active?.Status ?? string.Empty;
        _panel.IsOnHold = active?.IsOnHold ?? false;
        _panel.CanControlMedia = snapshotReady && pendingActive is null;
        _panel.CanSendDtmf = active is not null && _panel.CanControlMedia;
        _panel.IsMicrophoneMuted = snapshotReady ? muted : _settings.Audio.MicrophoneMuted;
        _panel.ResyncToggles();

        // Линии сменились — могла стать активной другая, пока исходящий ещё
        // звонит, или кончиться та, что забирала у него звук.
        if (snapshotReady) { UpdatePreAnswerAudio(); }
    }

    // --- Короткие статусы панели ------------------------------------------

    /// <summary>
    /// Слоты статусов в порядке важности: показывается первый занятый.
    /// </summary>
    ///
    /// <remarks>
    /// Слоты, а не одна строка: источники независимы — регистрация, тракт,
    /// поток собеседника, — и последний записавший не должен затирать
    /// важное. «Перезапускаю звук» посреди «Нет звука собеседника» — это два
    /// факта, и когда тракт поднимется, второй обязан остаться на месте.
    /// </remarks>
    private enum StatusSlot
    {
        Connection,
        Audio,
        Microphone,
        Inbound,
        MediaError,
        Network,
    }

    private readonly IUiTimer _monitor;
    private readonly Dictionary<StatusSlot, (string Key, string Glyph, bool IsWarning, DateTimeOffset? Until)> _statuses = [];
    private bool _wasRegistered;
    private DateTimeOffset? _registeringSince;
    private MediaSession? _watchedSession;
    private readonly InboundStreamWatch _inboundWatch = new();
    private long _lastSupportSample;
    private (InboundStreamKind Inbound, bool Poor)? _lastSupportMediaState;
    private readonly Queue<(int Concealed, int Received)> _qualityWindow = new();

    /// <summary>
    /// Сколько регистрация вправе молчать, прежде чем панель скажет «жду
    /// ответа сервера». Ответ в офисной сети приходит за десятки
    /// миллисекунд; две секунды — это уже ретрансмиссии, то есть потери.
    /// </summary>
    private static readonly TimeSpan RegistrationPatience = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Доля сокрытых кадров, с которой связь объявляется плохой: пять
    /// процентов — это синтез каждую секунду, и на слух это уже «робот».
    /// </summary>
    private const double PoorConcealment = 0.05;

    /// <summary>То же по потерям у собеседника, из его отчётов RTCP.</summary>
    private const double PoorRemoteLoss = 0.05;

    private void ShowStatus(
        StatusSlot slot,
        string key,
        string glyph,
        bool isWarning = false,
        TimeSpan? lifetime = null)
        => OnUi(() =>
        {
            _statuses[slot] = (key, glyph, isWarning, lifetime is { } span ? DateTimeOffset.Now + span : null);
            PublishStatus();
        });

    private void ClearStatus(StatusSlot slot)
        => OnUi(() =>
        {
            if (_statuses.Remove(slot))
            {
                PublishStatus();
            }
        });

    private void OnUi(Action action)
    {
        if (_ui.CheckAccess())
        {
            action();
        }
        else
        {
            _ui.Post(action);
        }
    }

    private void PublishStatus()
    {
        var now = DateTimeOffset.Now;
        foreach (var expired in _statuses.Where(entry => entry.Value.Until <= now).Select(entry => entry.Key).ToList())
        {
            _statuses.Remove(expired);
        }

        // Отключён решением оператора — статусов нет: это полное отключение,
        // и его несёт серая точка.
        if (_panel.IsOfflineByChoice || _statuses.Count == 0)
        {
            _panel.Activity = null;
            return;
        }

        var top = _statuses.OrderBy(entry => entry.Key).First().Value;
        _panel.Activity = new PanelActivity(Strings.Get(top.Key), top.Glyph, top.IsWarning);
    }

    private sealed class AudioRecoveryHold(string callId)
    {
        internal string CallId { get; } = callId;
        internal bool Pending { get; set; }
        internal bool Recovered { get; set; }
    }

    private AudioRecoveryHold? _audioRecoveryHold;

    private void HandleAudioRecoveryHold(string callId, VoiceAudioEvent value)
    {
        if (_audioRecoveryHold is { } current && current.CallId == callId)
        {
            if (value is VoiceAudioEvent.Restarted or VoiceAudioEvent.InputResumed)
            {
                current.Recovered = true;
                TryResumeAudioRecoveryHold();
            }
            else if (value is VoiceAudioEvent.Restarting)
            {
                current.Recovered = false;
            }

            return;
        }

        if (value is not VoiceAudioEvent.Restarting || !_settings.Panel.AutoHoldOnAudioFailure
            || _audioRecoveryHold is not null || _lines is not { } lines
            || !_records.TryGetValue(callId, out var record) || record.AnsweredAt is null
            || !lines.Lines.Any(line => line.CallId == callId && line.IsAudible))
        {
            return;
        }

        var recovery = new AudioRecoveryHold(callId);
        _audioRecoveryHold = recovery;
        _ = ChangeAudioRecoveryHoldAsync(lines, recovery, held: true);
    }

    private void TryResumeAudioRecoveryHold()
    {
        if (_audioRecoveryHold is not { } recovery || _lines is not { } lines)
        {
            return;
        }

        if (!lines.Lines.Any(line => line.CallId == recovery.CallId && line.IsHeldByOperator))
        {
            if (!recovery.Pending)
            {
                _audioRecoveryHold = null;
            }

            return;
        }

        if (recovery.Recovered && !recovery.Pending)
        {
            _ = ChangeAudioRecoveryHoldAsync(lines, recovery, held: false);
        }
    }

    private async Task ChangeAudioRecoveryHoldAsync(LineController lines, AudioRecoveryHold recovery, bool held)
    {
        recovery.Pending = true;
        bool confirmed = false;
        try
        {
            confirmed = await lines.HoldAsync(recovery.CallId, held).ConfigureAwait(true);
        }
        catch (Exception error)
        {
            _log($"удержание при восстановлении звука: {error.Message}");
        }
        finally
        {
            recovery.Pending = false;
            if (ReferenceEquals(_audioRecoveryHold, recovery) && confirmed != held)
            {
                _audioRecoveryHold = null;
            }

            SyncLines();
        }
    }

    private long? _audioRecoveryStartedAt;

    internal static bool ShouldRejectDuringAudioRecovery(bool enabled, long? startedAt, long now)
        => enabled && startedAt is long start && now - start is >= 0 and < 12_000;

    /// <summary>События тракта — в статусы.</summary>
    private void ShowAudioStatus(VoiceAudioEvent value)
    {
        switch (value)
        {
            case VoiceAudioEvent.Restarting:
                _audioRecoveryStartedAt ??= Environment.TickCount64;
                ShowStatus(StatusSlot.Audio, "StatusAudioRestarting", "speaker.wave.2");
                break;

            case VoiceAudioEvent.Restarted:
                _audioRecoveryStartedAt = null;
                // Новый тракт — заново неизвестно, молчит ли микрофон: его
                // проверка идёт на каждом подъёме и скажет сама.
                ClearStatus(StatusSlot.Audio);
                ClearStatus(StatusSlot.Microphone);
                break;

            case VoiceAudioEvent.Broken:
                _audioRecoveryStartedAt = null;
                ShowStatus(StatusSlot.Audio, "StatusAudioLost", "speaker.slash", isWarning: true);
                break;

            case VoiceAudioEvent.InputUnavailable:
                ShowStatus(StatusSlot.Microphone, "StatusMicUnavailable", "mic.slash.fill", isWarning: true);
                break;

            case VoiceAudioEvent.InputStalled:
                ClientEventLog.Shared.Record(ClientEventLog.Kind.Audio, ClientEventLog.Level.Warning,
                    "Микрофон не передаёт кадры");
                ShowStatus(StatusSlot.Microphone, "StatusMicStalled", "mic.slash.fill", isWarning: true);
                break;

            case VoiceAudioEvent.InputResumed:
                ClientEventLog.Shared.Record(ClientEventLog.Kind.Audio, ClientEventLog.Level.Info,
                    "Микрофон снова передаёт кадры");
                ClearStatus(StatusSlot.Microphone);
                break;

            case VoiceAudioEvent.InputSilent:
                ShowStatus(StatusSlot.Microphone, "StatusMicSilent", "mic.slash.fill", isWarning: true);
                break;
        }
    }

    /// <summary>Такт статусов: регистрация, поток собеседника, качество связи.</summary>
    private void MonitorTick()
    {
        TryResumeAudioRecoveryHold();
        if (!IsCallActive)
        {
            _audioRecoveryStartedAt = null;
        }

        if (_registeringSince is { } since
            && _wasRegistered
            && DateTimeOffset.Now - since >= RegistrationPatience)
        {
            ShowStatus(StatusSlot.Connection, "StatusWaitingServer", "clock", isWarning: true);
        }

        // Разговор, который сейчас в ухе: звук наш и уже ответили. Пока идут
        // гудки, станция вправе молчать, и «нет звука собеседника» там было
        // бы неправдой.
        MediaSession? session = null;
        foreach (var (callId, candidate) in _sessions)
        {
            if (candidate.OwnsAudio
                && candidate.IsReceivingAudio
                && _records.TryGetValue(callId, out var record)
                && record.AnsweredAt is not null)
            {
                session = candidate;
                break;
            }
        }

        if (session is null)
        {
            if (_watchedSession is not null)
            {
                _watchedSession = null;
                ClearStatus(StatusSlot.Inbound);
                ClearStatus(StatusSlot.Network);
            }

            if (_sessions.IsEmpty)
            {
                // Разговоров нет — про звук сказать нечего.
                ClearStatus(StatusSlot.Audio);
                ClearStatus(StatusSlot.Microphone);
            }

            PublishStatus();
            return;
        }

        if (!ReferenceEquals(session, _watchedSession))
        {
            _watchedSession = session;
            _lastSupportMediaState = null;
            _inboundWatch.Reset();
            _qualityWindow.Clear();
        }

        var statistics = session.Statistics;
        var inbound = _inboundWatch.Update(statistics.Received);
        switch (inbound.Kind)
        {
            case InboundStreamKind.NeverStarted:
                ShowStatus(StatusSlot.Inbound, "StatusNoInbound", "speaker.slash", isWarning: true);
                break;

            case InboundStreamKind.Stalled:
                ShowStatus(StatusSlot.Inbound, "StatusInboundStalled", "speaker.slash", isWarning: true);
                break;

            default:
                ClearStatus(StatusSlot.Inbound);
                break;
        }

        // Качество — по окну в пять секунд: доля спрятанных кадров у нас и
        // потери, о которых сообщает собеседник. Одиночная потеря не повод
        // пугать оператора, полсекунды синтеза за пять секунд — повод.
        _qualityWindow.Enqueue((statistics.Concealed, statistics.Received));
        while (_qualityWindow.Count > 5)
        {
            _qualityWindow.Dequeue();
        }

        var poor = false;
        if (_qualityWindow.Count == 5 && inbound.Kind is InboundStreamKind.Flowing)
        {
            var (firstConcealed, firstReceived) = _qualityWindow.Peek();
            var concealed = statistics.Concealed - firstConcealed;
            var received = statistics.Received - firstReceived;
            poor = concealed > 0 && (double)concealed / Math.Max(concealed + received, 1) >= PoorConcealment;
        }

        if (session.RemoteView is { } remote
            && DateTimeOffset.UtcNow - remote.UpdatedAt.ToUniversalTime() < TimeSpan.FromSeconds(15)
            && remote.FractionLost >= PoorRemoteLoss)
        {
            poor = true;
        }

        var mediaState = (inbound.Kind, poor);
        if (RecordSupportDiagnostic is { } diagnostic && (_lastSupportMediaState != mediaState
            || System.Diagnostics.Stopwatch.GetElapsedTime(_lastSupportSample) >= TimeSpan.FromSeconds(10)))
        {
            _lastSupportMediaState = mediaState;
            _lastSupportSample = System.Diagnostics.Stopwatch.GetTimestamp();
            string rtcp = session.RemoteView?.Summary ?? "нет данных";
            diagnostic($"RTP: вход={inbound.Kind}; принято={statistics.Received}; поздних={statistics.Late}; "
                + $"скрыто={statistics.Concealed}; выброшено={statistics.Dropped}; RTCP: {rtcp}");
        }

        if (poor)
        {
            ShowStatus(StatusSlot.Network, "StatusPoorNetwork", "exclamationmark.triangle", isWarning: true);
        }
        else
        {
            ClearStatus(StatusSlot.Network);
        }

        PublishStatus();
    }

    private void Trouble(string key, bool opensSettings)
        => _panel.Trouble = new Trouble(
            Strings.Get(key),
            "exclamationmark.triangle",
            IsFailure: true,
            opensSettings);

    public void Dispose()
    {
        foreach (var callId in _mediaStarts.Keys) { CancelMediaStart(callId); }
        if (_disposed) { return; }
        _disposed = true;
        Interlocked.Increment(ref _connectionRequest);
        // Синхронно: приложение закрывается, и ждать снятия регистрации дольше
        // мгновения нельзя — иначе выход выглядит зависанием.
        _settings.Audio.PropertyChanged -= OnAudioSettingsChanged;
        _monitor.Stop();
        SelfTest.Dispose();
        _lines = null;
        _running?.Cancel();
        _agent?.Dispose();
        _transport?.Dispose();
        _bus?.Dispose();
        _sounds.Dispose();
        _running?.Dispose();
    }
}
