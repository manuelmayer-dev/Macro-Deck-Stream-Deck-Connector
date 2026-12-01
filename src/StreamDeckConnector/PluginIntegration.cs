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
	private const string HostTooOldIssue = "host-renders-no-key-images";
	private const string OpenFailedIssue = "device-open-failed";
	private const string UnsupportedIssuePrefix = "unsupported-";
	private const string UntestedIssuePrefix = "untested-";
	private static readonly Uri _newIssueUrl = new(StreamDeckSupport.IssuesUrl + "/new");
	private static readonly TimeSpan _logoTimeout = TimeSpan.FromSeconds(1);

	private readonly ILogger _logger;
	private readonly StreamDeckDeviceManager _manager;
	private readonly ConcurrentDictionary<string, DeviceBridge> _bridges = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, string> _layoutIds = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, StreamDeckDevice> _registered = new(StringComparer.Ordinal);
	private readonly SemaphoreSlim _registrationGate = new(1, 1);
	private readonly object _startGate = new();
	private readonly object _sessionGate = new();
	private readonly Dictionary<string, IDeviceSession> _waitingSessions = new(StringComparer.Ordinal);
	private Task? _started;
	private volatile ILayoutProviderContext? _layouts;
	private volatile IDeviceProviderContext? _devices;
	private volatile string? _hidFailure;

	public PluginIntegration(ILogger logger, StreamDeckDeviceManager manager, StreamDeckDiagnosticsOptions diagnostics)
	{
		_logger = logger.ForContext<PluginIntegration>();
		_manager = manager;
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
			_layoutIds.Clear();
			foreach (var model in _manager.Devices.Select(device => device.Model).Distinct())
			{
				await EnsureLayoutAsync(model, cancellationToken).ConfigureAwait(false);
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
		await _registrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_devices = context;
			_registered.Clear();
		}
		finally
		{
			_registrationGate.Release();
		}

		foreach (var device in _manager.Devices)
		{
			await RegisterAsync(device, cancellationToken).ConfigureAwait(false);
		}
	}

	public async Task ShutdownAsync(CancellationToken cancellationToken = default)
	{
		_devices = null;
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(_logoTimeout);
		await Task.WhenAll(_bridges.Values.Select(bridge => bridge.ShowLogoAsync(timeout.Token))).ConfigureAwait(false);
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

		if (_bridges.Values.Any(bridge => bridge.HostSendsNoPictures))
		{
			issues.Add(new IntegrationIssue
			{
				Id = HostTooOldIssue,
				Title = Strings.Issues.HostTooOld.Title(),
				Description = Strings.Issues.HostTooOld.Description(),
				Severity = IntegrationIssueSeverity.Error,
			});
		}

		foreach (var failure in _manager.OpenFailures.Take(1))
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
		var writesDiagnostics = issueId == OpenFailedIssue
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
		if (bridge.Model.HasKeyImages && session.KeyImageFormat is null)
		{
			_logger.Warning(
				"Macro Deck sends no key pictures for {Model:l}. This plugin needs a Macro Deck version that renders key images, so the keys stay dark.",
				bridge.Model.Name);
		}

		bridge.OpenSession(session);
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

		if (!device.IsHardwareVerified)
		{
			_logger.Information(
				"{Model:l} has not been tested on real hardware by the maintainers. If something does not work, please open an issue at "
				+ StreamDeckSupport.IssuesUrl + " and attach the diagnostics from the action 'Write Stream Deck diagnostics to the log'.",
				device.Model.Name);
		}

		_ = RegisterAsync(device, CancellationToken.None);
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

	// Only the layouts of models that are actually attached are registered: every registration is a
	// host call, and the host limits how many a plugin may make in a burst.
	private async Task EnsureLayoutAsync(StreamDeckModel model, CancellationToken cancellationToken)
	{
		var localId = StreamDeckLayouts.LocalId(model);
		if (_layouts is not { } context || _layoutIds.ContainsKey(localId))
		{
			return;
		}

		var registration = await HostCalls.RetryAsync(() => context.RegisterLayoutAsync(StreamDeckLayouts.For(model), cancellationToken), cancellationToken).ConfigureAwait(false);
		_layoutIds[localId] = registration.LayoutId;
	}

	// One registration at a time, and one per attached device: the connect event and the provider
	// start-up both lead here and must not register the same device twice at once.
	private async Task RegisterAsync(StreamDeckDevice device, CancellationToken cancellationToken)
	{
		try
		{
			await _registrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				if (_devices is not { } context
					|| (_registered.TryGetValue(device.SerialNumber, out var known) && ReferenceEquals(known, device))
					|| !_manager.Devices.Contains(device))
				{
					return;
				}

				await EnsureLayoutAsync(device.Model, cancellationToken).ConfigureAwait(false);
				await HostCalls.RetryAsync(() => context.RegisterDeviceAsync(Describe(device), cancellationToken), cancellationToken).ConfigureAwait(false);
				_registered[device.SerialNumber] = device;
			}
			finally
			{
				_registrationGate.Release();
			}
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			_logger.Warning("Could not register {Model:l} with Macro Deck: {Error:l}", device.Model.Name, ex.Message);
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
