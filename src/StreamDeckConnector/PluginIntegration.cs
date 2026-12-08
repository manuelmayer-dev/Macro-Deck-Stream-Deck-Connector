using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Devices;
using MacroDeck.Sdk.Issues;
using MacroDeck.Sdk.Layouts;
using Serilog;
using StreamDeckConnector.Actions;
using StreamDeckConnector.Devices;

namespace StreamDeckConnector;

/// <summary>
/// Offers every attached Stream Deck to Macro Deck as a device. Macro Deck draws the keys, this plugin
/// only moves the finished pictures to the hardware and the key presses back.
/// </summary>
public sealed class PluginIntegration : IPluginIntegration, ILayoutProvider, IDeviceProvider, IIntegrationIssueProvider, IAsyncDisposable
{
	private const string Manufacturer = "Elgato";
	private const int MaxLogMessageLength = 3000;
	private const string HidUnavailableIssue = "hid-unavailable";
	private const string NoKeyPicturesIssue = "host-renders-no-key-images";
	private const string OpenFailedIssue = "device-open-failed";
	private const string ElgatoAppIssue = "elgato-app-running";
	private const string UnsupportedIssuePrefix = "unsupported-";
	private const string UntestedIssuePrefix = "untested-";
	private static readonly Uri _newIssueUrl = new(StreamDeckSupport.IssuesUrl + "/new");
	private static readonly TimeSpan _logoTimeout = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan _maxRegistrationRetryDelay = TimeSpan.FromSeconds(30);

	private readonly ILogger _logger;
	private readonly StreamDeckDeviceManager _manager;
	private readonly IElgatoApp _elgatoApp;
	private readonly ConcurrentDictionary<string, DeviceBridge> _bridges = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, string> _layoutIds = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, byte> _layoutsRegisteredThisRun = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, IDeviceSession> _sessionsRepaired = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, byte> _reportedStillDark = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, StreamDeckDevice> _registered = new(StringComparer.Ordinal);
	private readonly SemaphoreSlim _registrationGate = new(1, 1);
	private readonly object _startGate = new();
	private readonly object _sessionGate = new();
	private readonly Dictionary<string, IDeviceSession> _waitingSessions = new(StringComparer.Ordinal);
	private readonly TimeSpan _registrationRetryDelay;
	private CancellationTokenSource _providerRun = new();
	private Task? _started;
	private volatile ILayoutProviderContext? _layouts;
	private volatile IDeviceProviderContext? _devices;
	private volatile string? _hidFailure;

	public PluginIntegration(
		ILogger logger,
		StreamDeckDeviceManager manager,
		StreamDeckDiagnosticsOptions diagnostics,
		IElgatoApp elgatoApp,
		TimeSpan? registrationRetryDelay = null)
	{
		_logger = logger.ForContext<PluginIntegration>();
		_manager = manager;
		_elgatoApp = elgatoApp;
		_registrationRetryDelay = registrationRetryDelay ?? TimeSpan.FromSeconds(1);
		Actions =
		[
			new SetBrightnessAction(manager),
			new WriteDiagnosticsAction(this, diagnostics),
		];
	}

	public IReadOnlyList<IActionDefinition> Actions { get; }

	public string ProviderName => "Stream Deck";

	public Task InitializeAsync(IIntegrationContext context) => EnsureStartedAsync();

	public Task ShutdownAsync() => Task.CompletedTask;

	public async Task InitializeAsync(ILayoutProviderContext context, CancellationToken cancellationToken = default)
	{
		await EnsureStartedAsync().ConfigureAwait(false);
		await _registrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_layouts = context;
			// The host forgets a plugin's layouts when the plugin reconnects. The ids are kept so a device is
			// never described without its layout while they are registered again.
			_layoutsRegisteredThisRun.Clear();
			foreach (var model in _manager.Devices.Select(device => device.Model).Distinct())
			{
				// A failure must not escape: the SDK would then skip the device provider altogether. The
				// device registration registers the layout again before the device.
				try
				{
					await EnsureLayoutAsync(model, cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
				{
					_logger.Warning("Could not register the layout of {Model:l} with Macro Deck: {Error:l}", model.Name, ex.Message);
				}
			}
		}
		finally
		{
			_registrationGate.Release();
		}
	}

	public IReadOnlyList<LayoutDescriptor> GetLayouts() =>
		[.. StreamDeckLayouts.All.Where(layout => _layoutIds.ContainsKey(layout.Id))];

	public async Task InitializeAsync(IDeviceProviderContext context, CancellationToken cancellationToken = default)
	{
		await EnsureStartedAsync().ConfigureAwait(false);
		CancellationToken run;
		await _registrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_devices = context;
			_registered.Clear();
			run = RestartProviderRun();
		}
		finally
		{
			_registrationGate.Release();
		}

		foreach (var device in _manager.Devices)
		{
			await RegisterAsync(device, run).ConfigureAwait(false);
		}
	}

	public async Task ShutdownAsync(CancellationToken cancellationToken = default)
	{
		_devices = null;
		await _providerRun.CancelAsync().ConfigureAwait(false);
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(_logoTimeout);
		await Task.WhenAll(_bridges.Values.Select(bridge => bridge.ShowLogoAsync(onlyWithoutSession: false, timeout.Token))).ConfigureAwait(false);
	}

	public IReadOnlyList<DeviceDescriptor> GetDevices() => [.. _registered.Values.Select(Describe)];

	public Task OnSessionOpenedAsync(IDeviceSession session, CancellationToken cancellationToken = default)
	{
		DeviceBridge? bridge;
		lock (_sessionGate)
		{
			if (!_bridges.TryGetValue(session.ProviderDeviceId, out bridge))
			{
				// Macro Deck opens the session of every device it remembers as soon as the plugin connects,
				// plugged in or not, and does not open it again when the device registers later.
				if (_waitingSessions.Remove(session.ProviderDeviceId, out var replaced))
				{
					replaced.Closed -= OnWaitingSessionClosed;
				}

				_waitingSessions[session.ProviderDeviceId] = session;
				session.Closed += OnWaitingSessionClosed;
			}
		}

		if (bridge is null)
		{
			_logger.Debug("Macro Deck opened a session for a device that is not attached. It is kept until the device is plugged in.");
			return Task.CompletedTask;
		}

		OpenSession(bridge, session);
		return Task.CompletedTask;
	}

	public Task<IReadOnlyList<IntegrationIssue>> GetIssuesAsync(CancellationToken cancellationToken = default)
	{
		List<IntegrationIssue> issues = [];
		var elgatoAppRunning = IsElgatoAppInTheWay();
		if (elgatoAppRunning)
		{
			issues.Add(new IntegrationIssue
			{
				Id = ElgatoAppIssue,
				Title = Strings.Issues.ElgatoApp.Title(),
				Description = Strings.Issues.ElgatoApp.Description(),
				Severity = IntegrationIssueSeverity.Warning,
				ActionLabel = Strings.Issues.ElgatoApp.Action(),
				HelpUrl = new Uri(StreamDeckSupport.ReadmeUrl),
			});
		}

		if (_hidFailure is { } hidFailure)
		{
			issues.Add(new IntegrationIssue
			{
				Id = HidUnavailableIssue,
				Title = Strings.Issues.HidUnavailable.Title(),
				Description = Strings.Issues.HidUnavailable.Description(hidFailure),
				Severity = IntegrationIssueSeverity.Error,
				HelpUrl = _newIssueUrl,
			});
		}

		// Only once registering the deck again did not help: until then the plugin is still repairing it.
		if (_bridges.Values.Any(IsDarkAfterRepair))
		{
			issues.Add(new IntegrationIssue
			{
				Id = NoKeyPicturesIssue,
				Title = Strings.Issues.NoKeyPictures.Title(),
				Description = Strings.Issues.NoKeyPictures.Description(),
				Severity = IntegrationIssueSeverity.Error,
				ActionLabel = Strings.Issues.WriteDiagnostics(),
				HelpUrl = _newIssueUrl,
			});
		}

		// The Elgato app holding the deck is the likelier cause, and its issue already says what to do.
		foreach (var failure in _manager.OpenFailures.Take(elgatoAppRunning ? 0 : 1))
		{
			issues.Add(new IntegrationIssue
			{
				Id = OpenFailedIssue,
				Title = Strings.Issues.OpenFailed.Title(failure.ModelName),
				Description = Strings.Issues.OpenFailed.Description(failure.Error),
				Severity = IntegrationIssueSeverity.Warning,
				ActionLabel = Strings.Issues.WriteDiagnostics(),
				HelpUrl = new Uri(StreamDeckSupport.ReadmeUrl),
			});
		}

		foreach (var device in _manager.UnsupportedDevices)
		{
			issues.Add(new IntegrationIssue
			{
				Id = UnsupportedIssuePrefix + device.Key.ToLowerInvariant(),
				Title = Strings.Issues.Unsupported.Title(),
				Description = Strings.Issues.Unsupported.Description(
					ProductLabel(device),
					Hex(device.VendorId),
					Hex(device.ProductId)),
				Severity = IntegrationIssueSeverity.Warning,
				ActionLabel = Strings.Issues.WriteDiagnostics(),
				HelpUrl = _newIssueUrl,
			});
		}

		foreach (var model in _manager.Devices.Select(device => device.Model).Where(model => !model.VerifiedOnHardware).Distinct())
		{
			issues.Add(new IntegrationIssue
			{
				Id = UntestedIssuePrefix + StreamDeckLayouts.LocalId(model),
				Title = Strings.Issues.Untested.Title(model.Name),
				Description = Strings.Issues.Untested.Description(),
				Severity = IntegrationIssueSeverity.Info,
				ActionLabel = Strings.Issues.WriteDiagnostics(),
				HelpUrl = _newIssueUrl,
			});
		}

		return Task.FromResult<IReadOnlyList<IntegrationIssue>>(issues);
	}

	public async Task<IssueResolution> ResolveIssueAsync(string issueId, CancellationToken cancellationToken = default)
	{
		if (issueId == ElgatoAppIssue)
		{
			return await ReclaimFromElgatoAppAsync(cancellationToken).ConfigureAwait(false);
		}

		var writesDiagnostics = issueId is OpenFailedIssue or NoKeyPicturesIssue
			|| issueId.StartsWith(UnsupportedIssuePrefix, StringComparison.Ordinal)
			|| issueId.StartsWith(UntestedIssuePrefix, StringComparison.Ordinal);
		if (!writesDiagnostics)
		{
			return IssueResolution.Failed(Strings.Issues.NothingToDo());
		}

		if (issueId == OpenFailedIssue)
		{
			await _manager.RefreshAsync().ConfigureAwait(false);
		}

		WriteDiagnosticsToLog();
		return IssueResolution.Ok(Strings.Issues.DiagnosticsWritten());
	}

	private bool IsElgatoAppInTheWay() =>
		(_manager.Devices.Count > 0 || _manager.OpenFailures.Count > 0) && _elgatoApp.IsRunning();

	private async Task<IssueResolution> ReclaimFromElgatoAppAsync(CancellationToken cancellationToken)
	{
		if (_elgatoApp.IsRunning())
		{
			return IssueResolution.Failed(Strings.Issues.ElgatoApp.StillRunning());
		}

		await _manager.RefreshAsync().ConfigureAwait(false);
		// Where both could open the deck, the Elgato app drew over the keys and left them behind.
		await Task.WhenAll(_bridges.Values.Select(bridge => bridge.RepaintAsync(cancellationToken))).ConfigureAwait(false);
		_logger.Information("The Elgato Stream Deck app was closed, the Stream Decks were opened and painted again");
		return IssueResolution.Ok(Strings.Issues.ElgatoApp.Reclaimed());
	}

	public async ValueTask DisposeAsync()
	{
		_manager.DeviceConnected -= OnDeviceConnected;
		_manager.DeviceDisconnected -= OnDeviceDisconnected;
		lock (_sessionGate)
		{
			foreach (var session in _waitingSessions.Values)
			{
				session.Closed -= OnWaitingSessionClosed;
			}

			_waitingSessions.Clear();
		}

		foreach (var bridge in _bridges.Values)
		{
			await bridge.DisposeAsync().ConfigureAwait(false);
		}

		_bridges.Clear();
		await _providerRun.CancelAsync().ConfigureAwait(false);
		_registrationGate.Dispose();
	}

	/// <summary>Written in parts because Macro Deck caps the length of one log message.</summary>
	public void WriteDiagnosticsToLog()
	{
		var part = new StringBuilder();
		foreach (var line in DescribeDiagnostics().Split('\n'))
		{
			if (part.Length > 0 && part.Length + line.Length > MaxLogMessageLength)
			{
				_logger.Information("{Diagnostics:l}", part.ToString().TrimEnd());
				part.Clear().Append("Stream Deck diagnostics, continued").Append('\n');
			}

			part.Append(line).Append('\n');
		}

		_logger.Information("{Diagnostics:l}", part.ToString().TrimEnd());
	}

	/// <summary>A plain text snapshot a user can paste into an issue. Serial numbers are masked.</summary>
	public string DescribeDiagnostics()
	{
		var text = new StringBuilder(_manager.DescribeDiagnostics());
		text.AppendLine();
		text.AppendLine(CultureInfo.InvariantCulture, $"HID access: {_hidFailure ?? "working"}");
		text.AppendLine(CultureInfo.InvariantCulture, $"Devices known to this run: {_bridges.Count}, with an open Macro Deck session: {_bridges.Values.Count(bridge => bridge.HasSession)}");
		int waitingSessions;
		lock (_sessionGate)
		{
			waitingSessions = _waitingSessions.Count;
		}

		text.AppendLine(CultureInfo.InvariantCulture, $"Macro Deck sessions waiting for a device that is not attached: {waitingSessions}");
		foreach (var bridge in _bridges.Values)
		{
			var pictures = bridge.HostSendsNoPictures ? "host sends no key pictures" : "key pictures from host";
			text.AppendLine(CultureInfo.InvariantCulture, $"- {bridge.Model.Name} | serial ending {SerialMask.Tail(bridge.SerialNumber)} | session {(bridge.HasSession ? "open" : "closed")} | {pictures} | interactions sent {bridge.InteractionsSent}, lost {bridge.InteractionsLost} | last interaction problem: {bridge.LastInteractionProblem ?? "none"}");
		}

		return text.ToString();
	}

	private static string Hex(int value) => string.Create(CultureInfo.InvariantCulture, $"0x{value:X4}");

	private static string ProductLabel(UnsupportedDevice device) =>
		string.IsNullOrWhiteSpace(device.ProductName) ? Hex(device.ProductId) : device.ProductName;

	private Task EnsureStartedAsync()
	{
		lock (_startGate)
		{
			return _started ??= StartAsync();
		}
	}

	private async Task StartAsync()
	{
		_manager.DeviceConnected += OnDeviceConnected;
		_manager.DeviceDisconnected += OnDeviceDisconnected;
		try
		{
			await _manager.StartAsync().ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			// A missing native HID library or a blocked device node must not take the whole plugin down.
			_hidFailure = ex.Message;
			_logger.Error(
				ex,
				"USB HID access is not available, so no Stream Deck can be used. Please open an issue at " + StreamDeckSupport.IssuesUrl + " if this persists.");
		}
	}

	private void OpenSession(DeviceBridge bridge, IDeviceSession session)
	{
		bridge.OpenSession(session);
		RepairSessionWithoutPictures(bridge);
	}

	// Macro Deck decides when it opens a session whether it renders key pictures, from the layout it stored
	// for the device. A deck registered without its layout (by an earlier version of this plugin) keeps a
	// session without pictures. Registering it again with the layout makes Macro Deck open a new one.
	private void RepairSessionWithoutPictures(DeviceBridge bridge)
	{
		if (!bridge.HostSendsNoPictures || bridge.Session is not { } session)
		{
			return;
		}

		if (_sessionsRepaired.ContainsKey(bridge.SerialNumber))
		{
			if (IsDarkAfterRepair(bridge) && _reportedStillDark.TryAdd(bridge.SerialNumber, 0))
			{
				_logger.Warning(
					"Macro Deck sends no key pictures for {Model:l} even after it was registered again, so its keys stay dark. Please open an issue at "
					+ StreamDeckSupport.IssuesUrl + " and attach the diagnostics.",
					bridge.Model.Name);
			}

			return;
		}

		if (_devices is null || _manager.Devices.FirstOrDefault(device => device.SerialNumber == bridge.SerialNumber) is not { } device)
		{
			return;
		}

		_sessionsRepaired[bridge.SerialNumber] = session;
		_logger.Information("Macro Deck opened {Model:l} without key pictures. The deck is registered again with its layout.", bridge.Model.Name);
		_ = RegisterAgainAsync(device, _providerRun.Token);
	}

	private bool IsDarkAfterRepair(DeviceBridge bridge) =>
		bridge.HostSendsNoPictures
		&& _sessionsRepaired.TryGetValue(bridge.SerialNumber, out var repaired)
		&& !ReferenceEquals(repaired, bridge.Session);

	private async Task RegisterAgainAsync(StreamDeckDevice device, CancellationToken cancellationToken)
	{
		try
		{
			await _registrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				if (_devices is not { } context)
				{
					return;
				}

				_registered.TryRemove(device.SerialNumber, out _);
				await HostCalls.RetryAsync(() => context.UnregisterDeviceAsync(device.SerialNumber, cancellationToken), cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				_registrationGate.Release();
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			_logger.Warning("Could not withdraw {Model:l} from Macro Deck before registering it again: {Error:l}", device.Model.Name, ex.Message);
		}

		await RegisterAsync(device, cancellationToken).ConfigureAwait(false);
	}

	private void OnWaitingSessionClosed(object? sender, DeviceSessionClosedEventArgs e)
	{
		if (sender is not IDeviceSession session)
		{
			return;
		}

		session.Closed -= OnWaitingSessionClosed;
		lock (_sessionGate)
		{
			if (_waitingSessions.TryGetValue(session.ProviderDeviceId, out var waiting) && ReferenceEquals(waiting, session))
			{
				_waitingSessions.Remove(session.ProviderDeviceId);
			}
		}
	}

	private void OnDeviceConnected(StreamDeckDevice device)
	{
		DeviceBridge bridge;
		IDeviceSession? waiting;
		lock (_sessionGate)
		{
			bridge = BridgeFor(device);
			if (_waitingSessions.Remove(device.SerialNumber, out waiting))
			{
				waiting.Closed -= OnWaitingSessionClosed;
			}
		}

		bridge.AttachDevice(device);
		if (waiting is not null)
		{
			OpenSession(bridge, waiting);
		}
		else
		{
			RepairSessionWithoutPictures(bridge);
		}

		if (!device.IsHardwareVerified)
		{
			_logger.Information(
				"{Model:l} has not been tested on real hardware by the maintainers. If something does not work, please open an issue at "
				+ StreamDeckSupport.IssuesUrl + " and attach the diagnostics from the action 'Write Stream Deck diagnostics to the log'.",
				device.Model.Name);
		}

		_ = RegisterAsync(device, _providerRun.Token);
	}

	private void OnDeviceDisconnected(StreamDeckDevice device)
	{
		if (_bridges.TryGetValue(device.SerialNumber, out var bridge))
		{
			bridge.DetachDevice(device);
		}

		_registered.TryRemove(new KeyValuePair<string, StreamDeckDevice>(device.SerialNumber, device));

		// Another interface or a quick replug may already be live under the same id.
		if (!_manager.Devices.Any(other => other.SerialNumber == device.SerialNumber))
		{
			_ = ReportOfflineAsync(device);
		}
	}

	private DeviceBridge BridgeFor(StreamDeckDevice device)
	{
		while (true)
		{
			var bridge = _bridges.GetOrAdd(device.SerialNumber, serial => new DeviceBridge(serial, device.Model, _logger));
			if (bridge.Model == device.Model)
			{
				return bridge;
			}

			// The id now belongs to another model, so the old bridge's key grid no longer fits.
			if (_bridges.TryRemove(new KeyValuePair<string, DeviceBridge>(device.SerialNumber, bridge)))
			{
				_ = bridge.DisposeAsync().AsTask();
			}
		}
	}

	private CancellationToken RestartProviderRun()
	{
		// The previous source is cancelled but not disposed: a connect event may still be reading its token.
		var previous = _providerRun;
		_providerRun = new CancellationTokenSource();
		previous.Cancel();
		return _providerRun.Token;
	}

	// Only the layouts of models that are actually attached are registered: every registration is a
	// host call, and the host limits how many a plugin may make in a burst. False while there is no
	// layout context yet.
	private async Task<bool> EnsureLayoutAsync(StreamDeckModel model, CancellationToken cancellationToken)
	{
		var localId = StreamDeckLayouts.LocalId(model);
		if (_layouts is not { } context)
		{
			return false;
		}

		if (_layoutsRegisteredThisRun.ContainsKey(localId))
		{
			return true;
		}

		var registration = await HostCalls.RetryAsync(() => context.RegisterLayoutAsync(StreamDeckLayouts.For(model), cancellationToken), cancellationToken).ConfigureAwait(false);
		_layoutIds[localId] = registration.LayoutId;
		_layoutsRegisteredThisRun[localId] = 0;
		return true;
	}

	// A deck that could not be registered stays dark and unknown to Macro Deck, so a failed registration is
	// repeated in the background with a growing pause until it is taken, the deck is unplugged or the
	// provider stops. The first attempt is awaited, the repeats are not: they must not hold up start-up.
	private async Task RegisterAsync(StreamDeckDevice device, CancellationToken cancellationToken)
	{
		if (!await TryRegisterLoggedAsync(device, firstAttempt: true, cancellationToken).ConfigureAwait(false))
		{
			_ = RepeatRegistrationAsync(device, cancellationToken);
		}
	}

	private async Task RepeatRegistrationAsync(StreamDeckDevice device, CancellationToken cancellationToken)
	{
		var delay = _registrationRetryDelay;
		for (var attempt = 2; !cancellationToken.IsCancellationRequested; attempt++)
		{
			try
			{
				await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			if (await TryRegisterLoggedAsync(device, firstAttempt: false, cancellationToken).ConfigureAwait(false))
			{
				_logger.Information("{Model:l} is registered with Macro Deck after {Attempts} attempts.", device.Model.Name, attempt);
				return;
			}

			delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _maxRegistrationRetryDelay.Ticks));
		}
	}

	// True when nothing is left to do: registered, unplugged meanwhile, or the provider stopped.
	private async Task<bool> TryRegisterLoggedAsync(StreamDeckDevice device, bool firstAttempt, CancellationToken cancellationToken)
	{
		try
		{
			return await TryRegisterAsync(device, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return true;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			if (firstAttempt)
			{
				_logger.Warning("Could not register {Model:l} with Macro Deck, trying again: {Error:l}", device.Model.Name, ex.Message);
			}

			return false;
		}
	}

	// One registration at a time: the connect event and the provider start-up both lead here and must not
	// register the same device twice at once. True when nothing is left to do for this device.
	private async Task<bool> TryRegisterAsync(StreamDeckDevice device, CancellationToken cancellationToken)
	{
		await _registrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (_devices is not { } context
				|| (_registered.TryGetValue(device.SerialNumber, out var known) && ReferenceEquals(known, device))
				|| !_manager.Devices.Contains(device))
			{
				return true;
			}

			// Macro Deck decides from the layout whether it renders key pictures and which profile it creates,
			// so a deck with displays is never registered without one.
			if (!await EnsureLayoutAsync(device.Model, cancellationToken).ConfigureAwait(false) && device.Model.HasKeyImages)
			{
				return false;
			}

			await HostCalls.RetryAsync(() => context.RegisterDeviceAsync(Describe(device), cancellationToken), cancellationToken).ConfigureAwait(false);
			_registered[device.SerialNumber] = device;
			return true;
		}
		finally
		{
			_registrationGate.Release();
		}
	}

	private async Task ReportOfflineAsync(StreamDeckDevice device)
	{
		if (_devices is not { } context)
		{
			return;
		}

		try
		{
			await context.SetDevicePresenceAsync(device.SerialNumber, DevicePresence.Offline).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			_logger.Debug("Could not report {Model:l} as offline: {Error:l}", device.Model.Name, ex.Message);
		}
	}

	private DeviceDescriptor Describe(StreamDeckDevice device)
	{
		var model = device.Model;
		_layoutIds.TryGetValue(StreamDeckLayouts.LocalId(model), out var layoutId);
		return new DeviceDescriptor(
			device.SerialNumber,
			model.Name,
			Model: model.Name,
			Manufacturer: model.VendorId == StreamDeckModels.CorsairVendorId ? "Corsair" : Manufacturer,
			LayoutReference: layoutId,
			Capabilities: new DeviceCapabilities
			{
				KeyCount = model.KeyCount,
				DisplayCount = model.HasKeyImages ? model.KeyCount : 0,
				SupportsImages = model.HasKeyImages,
				SupportsText = model.HasKeyImages,
			});
	}
}
