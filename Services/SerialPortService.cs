using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SerialPortTool.Core.Enums;
using SerialPortTool.Helpers;
using SerialPortTool.Models;

namespace SerialPortTool.Services;

/// <summary>
/// 串口服务实现
/// </summary>
public class SerialPortService : ISerialPortService, IDisposable, IAsyncDisposable
{
    private readonly ILogger<SerialPortService> _logger;

    // Both maps are OrdinalIgnoreCase, matching MainViewModel._portsByName. COM names are
    // case-insensitive at the OS level (CreateFile accepts "com3" for "COM3"), and _ports is keyed by
    // whatever string the caller passed to OpenPortAsync. With the default ordinal comparer a
    // differently-cased close was a *silent* no-op — TryRemove missed, the port stayed open, and the
    // UI had already dropped the row, so nothing could close it again. The dictionaries are the only
    // place where two independently-sourced spellings of the same port could ever meet.
    private readonly ConcurrentDictionary<string, PortInstance> _ports =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastReconnectAttempt =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Text encoding per open port — used by the receive decoder, by validation, and by text sends.
    /// </summary>
    /// <remarks>
    /// Read from each port's own read thread (validation runs inline there, and the line assembler's
    /// factory resolves it), which is why this is a concurrent dictionary rather than state the UI thread
    /// owns — the same rule <c>MainViewModel._portsByName</c> follows. Entries are registered before a
    /// port opens and removed when it closes. A port that fails to open leaves its entry behind: that is
    /// one string per port name ever attempted, overwritten by the next open, and removing it from the
    /// failure paths would race a concurrent open that is already using it.
    /// </remarks>
    private readonly ConcurrentDictionary<string, string> _portTextEncodings =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IDataValidationService? _dataValidationService;
    private static readonly TimeSpan ReconnectCooldown = TimeSpan.FromSeconds(3);

    /// <summary>Set once, from the teardown path. Guards double teardown, not new opens.</summary>
    private volatile bool _disposed;

    public event EventHandler<DataReceivedEventArgs>? DataReceived;
    public event EventHandler<PortStateChangedEventArgs>? PortStateChanged;
    public event EventHandler<ErrorEventArgs>? ErrorOccurred;
    public event EventHandler<BaudRateDetectionRequestedEventArgs>? BaudRateDetectionRequested;

    // The old constructor also took an IBaudRateDetectorService and threaded it down to every
    // PortInstance, where it was stored and never read — baud-rate detection is driven from
    // MainViewModel, which owns the "close the port, probe, reopen" flow. The parameter is gone so the
    // dependency is no longer implied.
    public SerialPortService(ILogger<SerialPortService> logger,
        IDataValidationService? dataValidationService = null)
    {
        _logger = logger;
        _dataValidationService = dataValidationService;
    }

    public Task<IEnumerable<string>> GetAvailablePortsAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                var ports = SerialPort.GetPortNames();
                _logger.LogInformation("Found {Count} available ports", ports.Length);
                return ports.AsEnumerable();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting available ports");
                return Enumerable.Empty<string>();
            }
        });
    }

    /// <summary>
    /// Case-insensitive membership test against a scan result.
    /// </summary>
    /// <remarks>
    /// <c>List&lt;string&gt;.Contains</c> is ordinal, and the name asked for here comes from the caller
    /// (persisted settings, a previous session) while the list comes from the registry. A
    /// differently-cased spelling therefore looked like "this COM port does not exist", and the open
    /// was refused after a 1.5 s wait with a misleading message — while the port was in fact there.
    /// </remarks>
    private static bool IsListed(IEnumerable<string> ports, string portName)
        => ports.Any(p => string.Equals(p, portName, StringComparison.OrdinalIgnoreCase));

    public async Task<bool> OpenPortAsync(SerialPortConfig config)
    {
        if (string.IsNullOrEmpty(config.PortName))
        {
            _logger.LogWarning("Port name is empty");
            return false;
        }

        if (_disposed)
        {
            _logger.LogWarning("Refusing to open port {PortName}: the serial service is shutting down",
                config.PortName);
            return false;
        }

        if (_ports.ContainsKey(config.PortName))
        {
            _logger.LogWarning("Port {PortName} is already open", config.PortName);
            return false;
        }

        try
        {
            // Verify port is actually available before attempting to open
            // Retry availability check to handle OS handle release delay after recent close
            var availablePorts = (await GetAvailablePortsAsync()).ToList();
            if (!IsListed(availablePorts, config.PortName))
            {
                _logger.LogInformation("Port {PortName} not immediately available, waiting for OS to release handle", config.PortName);

                // Wait for OS to release the serial port handle (classic Windows SerialPort issue)
                for (int waitAttempt = 0; waitAttempt < 3 && !IsListed(availablePorts, config.PortName); waitAttempt++)
                {
                    await Task.Delay(500);
                    availablePorts = (await GetAvailablePortsAsync()).ToList();
                    _logger.LogDebug("Port availability recheck (attempt {Attempt}/3): {Available}",
                        waitAttempt + 1, string.Join(", ", availablePorts));
                }

                if (!IsListed(availablePorts, config.PortName))
                {
                    _logger.LogWarning("Port {PortName} is not available in the system after waiting", config.PortName);
                    return false;
                }

                _logger.LogInformation("Port {PortName} became available after waiting for handle release", config.PortName);
            }

            // Register the encoding before the handle is opened, so no chunk can be decoded — or
            // validated — with the previous encoding. Assigning it after the open leaves a window in
            // which the first bytes from a GB18030 device are judged against UTF-8 and can be discarded.
            SetPortTextEncoding(config.PortName, config.TextEncodingName);

            var portInstance = new PortInstance(config, _logger, _dataValidationService, this);
            
            // Subscribe to events
            portInstance.DataReceived += OnPortDataReceived;
            portInstance.ErrorOccurred += OnPortError;

            // Open the port with retry logic
            bool opened = false;
            int retryCount = 0;
            const int maxRetries = 3;
            
            while (!opened && retryCount < maxRetries)
            {
                opened = await portInstance.OpenAsync();
                
                if (!opened)
                {
                    retryCount++;
                    _logger.LogWarning("Failed to open port {PortName} (attempt {Attempt}/{Max})",
                        config.PortName, retryCount, maxRetries);
                    
                    if (retryCount < maxRetries)
                    {
                        // Wait longer before retry to allow OS to release resources
                        await Task.Delay(500);
                    }
                }
            }
            
            if (opened)
            {
                // Teardown may have run while this open was in flight (app shutdown disposes the whole
                // container). Registering the instance now would leave an open handle that nothing
                // owns: _ports has already been cleared and no further teardown is coming.
                if (_disposed)
                {
                    _logger.LogWarning(
                        "Port {PortName} finished opening during shutdown; closing it again",
                        config.PortName);
                    portInstance.RequestTeardown();
                    portInstance.Dispose();
                    return false;
                }

                // TryAdd, not the indexer: the ContainsKey check at the top of this method is separated
                // from here by several awaits (availability probe, up to 3 open attempts with 500 ms
                // backoff), so two concurrent open calls for the same port can both get this far. With
                // the indexer the loser's instance was overwritten and dropped — an open SerialPort
                // that nothing ever disposes. The loser is closed here instead.
                if (!_ports.TryAdd(config.PortName, portInstance))
                {
                    _logger.LogWarning(
                        "Port {PortName} was already registered by a concurrent open; discarding the duplicate instance",
                        config.PortName);
                    try
                    {
                        portInstance.RequestTeardown();
                        portInstance.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error disposing the duplicate instance for port {PortName}", config.PortName);
                    }

                    return false;
                }

                RaisePortStateChanged(config.PortName, ConnectionState.Disconnected, ConnectionState.Connected);
                _logger.LogInformation("Port {PortName} opened successfully", config.PortName);
                return true;
            }
            else
            {
                portInstance.BeginShutdown();
                portInstance.Dispose();
                _logger.LogError("Failed to open port {PortName} after {MaxRetries} attempts",
                    config.PortName, maxRetries);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error opening port {PortName}", config.PortName);
            RaiseError(config.PortName, ex);
            return false;
        }
    }

    public async Task ClosePortAsync(string portName)
    {
        if (_ports.TryRemove(portName, out var portInstance))
        {
            try
            {
                _logger.LogInformation("Closing port {PortName}", portName);

                // Mark the instance as torn down before anything else. The auto-reconnect path runs
                // close → 500 ms delay → open on this very instance, so a user close landing inside
                // that window used to be undone by the reconnect: the port came back open while
                // _ports no longer had it — an open handle that neither the service nor the UI could
                // reach, i.e. "the port can only be released by exiting the app". The flag makes the
                // reopen refuse to happen.
                portInstance.RequestTeardown();

                // Unsubscribe from events first to prevent callbacks during disposal
                try
                {
                    portInstance.DataReceived -= OnPortDataReceived;
                    portInstance.ErrorOccurred -= OnPortError;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error unsubscribing from port {PortName} events", portName);
                }

                // Close the port (CloseAsync handles event teardown, buffer discard and
                // timeout-guarded dispose internally)
                await portInstance.CloseAsync();

                // Clear stale validation state so it doesn't affect next open
                _dataValidationService?.ResetValidationState(portName);

                // Clear reconnection cooldown so port can be reopened immediately
                _lastReconnectAttempt.TryRemove(portName, out _);

                // Drop the encoding with the port. It is not lost: the ViewModel remembers it per port and
                // re-registers it on the next open, so keeping a second copy here could only drift.
                _portTextEncodings.TryRemove(portName, out _);

                RaisePortStateChanged(portName, ConnectionState.Connected, ConnectionState.Disconnected);
                _logger.LogInformation("Port {PortName} closed successfully", portName);

                // Dispose the instance
                try
                {
                    portInstance.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error disposing port {PortName} instance", portName);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error closing port {PortName}", portName);
            }
        }
        else
        {
            _logger.LogWarning("Attempted to close port {PortName} but it was not in the open ports collection", portName);
        }
    }

    public async Task<int> OpenAllPortsAsync(SerialPortConfig defaultConfig,
        Func<string, string?>? encodingNameForPort = null)
    {
        var availablePorts = await GetAvailablePortsAsync();
        var openedCount = 0;

        foreach (var portName in availablePorts)
        {
            // Skip ports that are already open
            if (_ports.ContainsKey(portName))
            {
                _logger.LogInformation("Port {PortName} is already open, skipping", portName);
                continue;
            }

            try
            {
                var config = new SerialPortConfig
                {
                    PortName = portName,
                    BaudRate = defaultConfig.BaudRate,
                    DataBits = defaultConfig.DataBits,
                    StopBits = defaultConfig.StopBits,
                    Parity = defaultConfig.Parity,
                    Handshake = defaultConfig.Handshake,
                    ReadTimeout = defaultConfig.ReadTimeout,
                    WriteTimeout = defaultConfig.WriteTimeout,
                    AutoReconnect = defaultConfig.AutoReconnect,
                    ReconnectInterval = defaultConfig.ReconnectInterval,
                    TextEncodingName = encodingNameForPort?.Invoke(portName) ?? defaultConfig.TextEncodingName
                };

                var opened = await OpenPortAsync(config);
                if (opened)
                {
                    openedCount++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error opening port {PortName} during batch open", portName);
            }
        }

        _logger.LogInformation("Opened {Count} ports out of {Total} available", openedCount, availablePorts.Count());
        return openedCount;
    }

    public async Task CloseAllPortsAsync()
    {
        var closeTasks = _ports.Keys.Select(ClosePortAsync).ToList();
        await Task.WhenAll(closeTasks);
        _logger.LogInformation("All ports closed");
    }

    public bool IsPortOpen(string portName)
    {
        return _ports.TryGetValue(portName, out var port) && port.IsOpen;
    }

    public async Task SendDataAsync(string portName, byte[] data)
    {
        if (_ports.TryGetValue(portName, out var port))
        {
            try
            {
                await port.SendDataAsync(data);
                _logger.LogDebug("Sent {Count} bytes to {PortName}", data.Length, portName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending data to {PortName}", portName);
                RaiseError(portName, ex);
                throw;
            }
        }
        else
        {
            throw new InvalidOperationException($"Port {portName} is not open");
        }
    }

    public void SetPortTextEncoding(string portName, string encodingName)
    {
        if (string.IsNullOrEmpty(portName))
        {
            return;
        }

        var normalized = SerialEncodings.Normalize(encodingName);
        if (!SerialEncodings.IsSupported(encodingName))
        {
            // Worth a warning: this is the "settings.json names something we do not have" case, which
            // would otherwise be invisible because the fallback is silent by design.
            _logger.LogWarning("Unknown text encoding '{Encoding}' for port {PortName}; using {Fallback}",
                encodingName, portName, normalized);
        }

        _portTextEncodings[portName] = normalized;
        _logger.LogInformation("Text encoding for port {PortName} set to {Encoding}", portName, normalized);
    }

    public string GetPortTextEncodingName(string portName)
        => _portTextEncodings.TryGetValue(portName, out var name) ? name : SerialEncodings.Utf8Name;

    /// <summary>
    /// Resolved encoding for one port; the default when nothing was registered.
    /// </summary>
    /// <remarks>
    /// Not on the interface: the only consumer is <see cref="PortInstance"/>, which is nested in this
    /// class, and every caller outside it wants the name (for display and persistence) rather than the
    /// <see cref="Encoding"/> instance.
    /// </remarks>
    private Encoding GetPortTextEncoding(string portName)
        => SerialEncodings.Resolve(GetPortTextEncodingName(portName));

    public SerialPortConfig? GetPortConfig(string portName)
    {
        return _ports.TryGetValue(portName, out var port) ? port.Config : null;
    }

    public IEnumerable<string> GetOpenPorts()
    {
        return _ports.Keys.ToList();
    }

    public PortStatistics GetStatistics(string portName)
    {
        if (_ports.TryGetValue(portName, out var port))
        {
            return port.Statistics;
        }
        return new PortStatistics { PortName = portName };
    }

    private void OnPortDataReceived(object? sender, DataReceivedEventArgs e)
    {
        DataReceived?.Invoke(this, e);
    }

    private void OnPortError(object? sender, ErrorEventArgs e)
    {
        ErrorOccurred?.Invoke(this, e);

        // Overrun / Frame / RXOver / RXParity are per-character receive errors: the driver reports
        // the lost bytes and keeps the port open, and subsequent data still arrives on the same
        // handle. Reconnecting on them only discards the driver buffer, leaves the port unread for
        // the whole reconnect delay and logs a misleading "reconnected" event — one dropped byte
        // turned into seconds of missing log. Reconnect remains for errors that mean the port or
        // device is gone (read/write exceptions, device removal).
        if (e.IsRecoverable)
        {
            return;
        }

        // Auto reconnect if enabled, with cooldown to prevent reconnect storm
        if (_ports.TryGetValue(e.PortName, out var port) && port.Config.AutoReconnect)
        {
            if (!TryClaimReconnectSlot(e.PortName, DateTime.UtcNow))
            {
                return; // Skip reconnect, still in cooldown
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(port.Config.ReconnectInterval);
                await TryReconnectAsync(e.PortName);
            });
        }
    }

    /// <summary>
    /// Claims the per-port reconnect slot when the cooldown has elapsed, atomically.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This used to be a <c>TryGetValue</c> followed by an indexer write, so two error callbacks
    /// arriving together could both pass the cooldown check and each start a reconnect. The COM port
    /// is OS-exclusive in the usual case, so the two reopens cannot both end up holding the port —
    /// but the loser's close/open cycle still churns the handle while the winner is settling, and
    /// reports state ("reconnected") that the next line contradicts.
    /// </para>
    /// <para>
    /// A CAS loop rather than <c>AddOrUpdate</c>: that factory is allowed to run more than once per
    /// call, so a caller could publish a timestamp and still lose the race.
    /// </para>
    /// </remarks>
    private bool TryClaimReconnectSlot(string portName, DateTime now)
    {
        while (true)
        {
            if (_lastReconnectAttempt.TryGetValue(portName, out var lastAttempt))
            {
                if (now - lastAttempt < ReconnectCooldown)
                {
                    return false;
                }

                if (_lastReconnectAttempt.TryUpdate(portName, now, lastAttempt))
                {
                    return true;
                }
            }
            else if (_lastReconnectAttempt.TryAdd(portName, now))
            {
                return true;
            }

            // Lost the race with a concurrent claim: re-read the slot and decide again.
        }
    }

    private async Task TryReconnectAsync(string portName)
    {
        if (!_ports.TryGetValue(portName, out var port))
        {
            // Closed while the reconnect was waiting out its interval/delay.
            return;
        }

        try
        {
            _logger.LogInformation("Attempting to reconnect {PortName}", portName);

            if (!await port.ReconnectAsync())
            {
                // The port was torn down while the reconnect was in flight (a user close, or app
                // shutdown). Reopening it here is what produced the untracked open handle, so the
                // reconnect now gives up instead.
                _logger.LogInformation(
                    "Reconnect of {PortName} was abandoned because the port was closed", portName);
                return;
            }

            // Second window, between the reopen and this line: the close may have won again. The
            // handle itself is already closed (the close path took it back); this only keeps us
            // from announcing "Connected" for a port that is gone.
            if (!_ports.TryGetValue(portName, out var current) || !ReferenceEquals(current, port))
            {
                _logger.LogInformation(
                    "Port {PortName} was closed during the reconnect; dropping the reconnect result", portName);
                return;
            }

            RaisePortStateChanged(portName, ConnectionState.Error, ConnectionState.Connected);
            _logger.LogInformation("Port {PortName} reconnected successfully", portName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reconnect {PortName}", portName);
        }
    }

    private void RaisePortStateChanged(string portName, ConnectionState oldState, ConnectionState newState)
    {
        PortStateChanged?.Invoke(this, new PortStateChangedEventArgs
        {
            PortName = portName,
            OldState = oldState,
            NewState = newState
        });
    }

    private void RaiseError(string portName, Exception exception)
    {
        ErrorOccurred?.Invoke(this, new ErrorEventArgs
        {
            PortName = portName,
            Exception = exception,
            ErrorMessage = exception.Message
        });
    }

    /// <summary>
    /// Synchronous, best-effort teardown.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The real path is <see cref="DisposeAsync"/>: the container is torn down through
    /// <c>ServiceProvider.DisposeAsync()</c> in <c>App.OnWindowClosed</c>, which prefers
    /// <see cref="IAsyncDisposable"/>. This method exists so a synchronously disposed container still
    /// closes the ports instead of leaking every COM handle.
    /// </para>
    /// <para>
    /// No <c>Task.Run(...).Wait(timeout)</c> here on purpose. <c>SerialPort.Close()</c> is already a
    /// synchronous call, so wrapping it in a task we then wait on with a timeout bounds nothing: the
    /// wait returns <c>false</c> and the task keeps running, so the port ends up being disposed while
    /// its own <c>Close()</c> is still in flight. That is where the "ports leak / the handle is used
    /// after close" class of bugs came from.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        foreach (var portName in _ports.Keys.ToList())
        {
            DisposePortInstance(portName, "Dispose");
        }

        _ports.Clear();
    }

    /// <summary>
    /// Closes every port asynchronously, then disposes any instance that could not be closed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            await CloseAllPortsAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error during SerialPortService.DisposeAsync");
        }

        // Anything still present failed to close (or never got its turn). Dispose it synchronously
        // rather than dropping the reference: a dropped PortInstance is a SerialPort that is never
        // disposed, i.e. a leaked COM handle — which then shows up as "the port won't reopen".
        foreach (var portName in _ports.Keys.ToList())
        {
            DisposePortInstance(portName, "DisposeAsync");
        }

        _ports.Clear();
    }

    private void DisposePortInstance(string portName, string caller)
    {
        if (!_ports.TryRemove(portName, out var portInstance))
        {
            return;
        }

        try
        {
            // Stop in-flight sends first, then close: the other order lets a queued write land on a
            // half-disposed port. RequestTeardown also makes a concurrent OpenAsync/ReconnectAsync
            // refuse to publish a handle after this point.
            portInstance.RequestTeardown();
            portInstance.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error disposing port {PortName} during {Caller}", portName, caller);
        }
    }

    /// <summary>
    /// 单个串口实例
    /// </summary>
    private class PortInstance : IDisposable
    {
        private SerialPort? _serialPort;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ILogger _logger;
        private readonly IDataValidationService? _dataValidationService;
        private readonly SerialPortService _parentService;
        private volatile bool _isClosing = false; // Flag to prevent DataReceived during close

        // Serializes every transition of _serialPort (publish while opening, take while closing or
        // disposing) together with _teardownRequested. Written on the open/close threads only, never
        // on the read path, so it costs nothing under load.
        private readonly object _lifecycleLock = new();

        // Set once when the *owner* tears this instance down: a user close, app shutdown, or the
        // duplicate-instance discard in OpenPortAsync. Purely instance-internal closes (the
        // auto-reconnect's own close) deliberately do not set it.
        //
        // Without it, a reconnect that was between its 500 ms delay and its reopen would resurrect a
        // port that had just been closed: the handle came back open while _ports (and the UI) no
        // longer knew about it, so nothing could close it again — the user had to exit the app to
        // release COMx. See SerialPortService.ClosePortAsync.
        private volatile bool _teardownRequested;

        // Cancels writes that are already waiting on / inside a send when the port is closing.
        // Null while the port is not open, so a send on a closed port fails fast with
        // InvalidOperationException instead of blocking on the write lock.
        //
        // Deliberately never disposed — see Dispose() below for why both this and _writeLock are
        // handed to the GC instead of being torn down.
        private CancellationTokenSource? _writeCts;

        // Reused scratch buffer for SerialPort.Read(...). The DataReceived event is delivered on a
        // single worker thread per port (the SerialPort internal "DataReceived" thread), and the
        // _isClosing flag gates re-entrance during shutdown — so a non-locked, grow-on-demand
        // buffer is safe and avoids allocating a fresh byte[] on every chunk under high baud
        // rates. Every chunk handed to the receive pump is a freshly-allocated, exact-sized copy
        // so the pump can process it after this thread has reused the scratch buffer.
        private byte[] _readScratch = Array.Empty<byte>();

        // Driver receive buffer size requested when opening the port (SerialPort default is 4096).
        // Larger gives the read callback time to run without the driver dropping bytes.
        private const int SerialReadBufferSize = 64 * 1024;

        // Read callback → receive pump hand-off. The SerialPort DataReceived callback used to do the
        // whole receive job inline (validation, line splitting, per-line LogEntry allocation and
        // the file-log/UI enqueue in MainViewModel.OnDataReceived). That work sat on the driver's
        // event thread, so any slow chunk delayed the next Read and the driver's buffer filled up
        // ("Serial error: Overrun"). The callback now only reads and enqueues; one pump per port
        // drains the queue in order, so the per-port decoder and validation state are still touched
        // by a single thread and chunks are still processed in arrival order.
        //
        // Bounded so a stalled consumer cannot grow memory without limit; a chunk that arrives while
        // the queue is full is dropped and counted (the same data loss an overrun would produce, but
        // visible in the app log instead of silent).
        //
        // SingleReader is false because BeginShutdown drains the queue from the close thread.
        private const int ReceiveQueueCapacity = 1024;
        private readonly Channel<byte[]> _receiveQueue = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(ReceiveQueueCapacity)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        private long _droppedReceiveChunks;
        private long _lastDropLogTicks;

        // Tick count (Environment.TickCount64) until which incoming chunks are dropped after a
        // PauseProcessing verdict. Written by the receive pump and read by the read thread.
        private long _validationPauseUntilTicks;

        public SerialPortConfig Config { get; }
        public PortStatistics Statistics { get; } = new();
        public bool IsOpen => _serialPort?.IsOpen ?? false;

        public event EventHandler<DataReceivedEventArgs>? DataReceived;
        public event EventHandler<ErrorEventArgs>? ErrorOccurred;

        public PortInstance(SerialPortConfig config, ILogger logger,
            IDataValidationService? dataValidationService,
            SerialPortService parentService)
        {
            Config = config;
            _logger = logger;
            _dataValidationService = dataValidationService;
            _parentService = parentService;
            Statistics.PortName = config.PortName;

            // One pump for the lifetime of the PortInstance: reconnects reuse the instance, so the
            // pump keeps running across close/reopen and Dispose completes its channel.
            _ = Task.Run(RunReceivePumpAsync);
        }

        public Task<bool> OpenAsync()
        {
            return Task.Run(() =>
            {
                // A torn-down instance must never open a port again. This is what makes a user close
                // win over the auto-reconnect (or a baud-rate switch) that is already in flight.
                if (_teardownRequested)
                {
                    _logger.LogInformation(
                        "Refusing to open {PortName}: the port has already been closed", Config.PortName);
                    return false;
                }

                // Drain any leftovers from the previous session while _isClosing is still true, then
                // reset it — ensures chunks read just before the close cannot surface after reopen.
                DrainReceiveQueue();
                _isClosing = false;

                // Fresh cancellation source per session: the previous one was cancelled by the close
                // path, and reusing it would make every send after a reopen fail immediately.
                Volatile.Write(ref _writeCts, new CancellationTokenSource());

                SerialPort? port = null;
                try
                {
                    // Dispose existing port if any
                    if (_serialPort != null)
                    {
                        var oldPort = _serialPort;
                        _serialPort = null;
                        
                        // Every step of this teardown used to be an empty catch. A port that fails to
                        // close is exactly the situation where the user reports "it won't reopen", so
                        // swallowing the reason left nothing to diagnose with. None of it is fatal, so
                        // the errors are logged rather than propagated.
                        try
                        {
                            // Unsubscribe events first
                            try
                            {
                                oldPort.DataReceived -= SerialPort_DataReceived;
                                oldPort.ErrorReceived -= SerialPort_ErrorReceived;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Error unsubscribing from the previous instance of port {PortName}", Config.PortName);
                            }

                            // Close if open
                            if (oldPort.IsOpen)
                            {
                                try
                                {
                                    oldPort.Close();
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Error closing the previous instance of port {PortName}", Config.PortName);
                                }
                            }

                            // Dispose - catch known .NET bug
                            try
                            {
                                oldPort.Dispose();
                            }
                            catch (NullReferenceException ex)
                            {
                                // Known .NET SerialPort bug - safe to ignore, but still worth recording.
                                _logger.LogDebug(ex, "Ignored the known NullReferenceException from SerialPort.Dispose() on port {PortName}", Config.PortName);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Unexpected error disposing the previous instance of port {PortName}", Config.PortName);
                        }
                    }

                    // Create new port instance
                    port = new SerialPort
                    {
                        PortName = Config.PortName,
                        BaudRate = Config.BaudRate,
                        DataBits = Config.DataBits,
                        StopBits = Config.StopBits,
                        Parity = Config.Parity,
                        Handshake = Config.Handshake,
                        ReadTimeout = Config.ReadTimeout,
                        WriteTimeout = Config.WriteTimeout,
                        // The driver-side receive buffer (SetupComm). SerialPort defaults to 4 KB,
                        // which at high baud rates holds only a few milliseconds of traffic — a GC
                        // pause or a busy core is enough to overrun it. Must be assigned before Open.
                        ReadBufferSize = SerialReadBufferSize
                    };

                    // Attach event handlers before opening
                    port.DataReceived += SerialPort_DataReceived;
                    port.ErrorReceived += SerialPort_ErrorReceived;

                    // Open the port
                    port.Open();
                    
                    // CRITICAL: Discard any residual data in the buffers immediately after opening
                    // This prevents "ghost" logs from previous sessions that might be stuck in the driver/OS
                    try
                    {
                        if (port.IsOpen)
                        {
                            port.DiscardInBuffer();
                            port.DiscardOutBuffer();
                            _logger.LogDebug("Discarded residual buffers after opening port {PortName}", Config.PortName);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to discard buffers after opening port {PortName}", Config.PortName);
                    }
                    
                    // Publish only under the lifecycle lock, and only if no teardown was requested in
                    // the meantime and no concurrent open on this instance has already published a
                    // handle. A bare assignment here could land *after* ClosePortAsync had already
                    // looked at _serialPort (and seen null), which left an open handle that nothing
                    // tracked — the "ports leak until the app exits" bug. The "already published"
                    // half covers virtual serial drivers (which do allow a second open of the same
                    // port) and any future caller that opens one instance twice: replacing the field
                    // would drop the winner's handle without closing it.
                    lock (_lifecycleLock)
                    {
                        if (!_teardownRequested && _serialPort is null)
                        {
                            _serialPort = port;
                            Statistics.ConnectedAt = DateTime.Now;
                            return true;
                        }
                    }

                    // Rejected: we own this handle now, so it is ours to release.
                    _logger.LogInformation(
                        _teardownRequested
                            ? "Port {PortName} was closed while it was opening; discarding the new handle"
                            : "Port {PortName} was opened twice concurrently; discarding the duplicate handle",
                        Config.PortName);
                    try
                    {
                        port.DataReceived -= SerialPort_DataReceived;
                        port.ErrorReceived -= SerialPort_ErrorReceived;
                        if (port.IsOpen)
                        {
                            port.Close();
                        }
                        port.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error discarding the handle opened for closed port {PortName}",
                            Config.PortName);
                    }

                    return false;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to open port {PortName}", Config.PortName);
                    
                    // Clean up the local port instance if it was created
                    if (port != null)
                    {
                        try
                        {
                            port.DataReceived -= SerialPort_DataReceived;
                            port.ErrorReceived -= SerialPort_ErrorReceived;
                            
                            if (port.IsOpen)
                            {
                                port.Close();
                            }
                            
                            port.Dispose();
                        }
                        catch (Exception cleanupEx)
                        {
                            // Not fatal (the open already failed), but a handle that refuses to close
                            // here is what makes the next open attempt fail with "access denied".
                            _logger.LogWarning(cleanupEx, "Error cleaning up the failed open of port {PortName}", Config.PortName);
                        }
                    }
                    
                    // Ensure field is null on failure
                    _serialPort = null;
                    
                    RaiseError(ex);
                    return false;
                }
            });
        }

        /// <summary>
        /// Stops this session: no more received data is processed and in-flight sends are aborted.
        /// </summary>
        /// <remarks>
        /// Used by the teardown paths, which must stop writers *before* closing the port — closing
        /// first lets a queued write land on a half-disposed <see cref="SerialPort"/>.
        /// </remarks>
        public void BeginShutdown()
        {
            _isClosing = true;
            Interlocked.Exchange(ref _writeCts, null)?.Cancel();

            // Drop chunks still waiting for the pump. During a reconnect the same instance is
            // reopened ~500 ms later; draining here guarantees nothing read in the old session
            // surfaces after the new session is connected.
            DrainReceiveQueue();
        }

        private void DrainReceiveQueue()
        {
            while (_receiveQueue.Reader.TryRead(out _))
            {
            }
        }

        /// <summary>
        /// Marks this instance as closed for good: no <see cref="OpenAsync"/> or
        /// <see cref="ReconnectAsync"/> will publish a handle afterwards.
        /// </summary>
        /// <remarks>
        /// Called by the owner (<see cref="SerialPortService"/>) on a user close, app shutdown and
        /// the duplicate-instance discard. Instance-internal closes — the reconnect's own
        /// <see cref="CloseAsync"/> — do not call it, because those are followed by a deliberate
        /// reopen.
        /// </remarks>
        public void RequestTeardown()
        {
            // Under the lock so it is ordered against the publish step of a concurrent OpenAsync:
            // either the publish sees the flag and discards its handle, or it publishes first and
            // the close that follows this call takes the handle back.
            lock (_lifecycleLock)
            {
                _teardownRequested = true;
            }

            BeginShutdown();
        }

        public Task CloseAsync()
        {
            // Runs on a pool thread: Close() can block on a wedged driver, and callers await this from
            // the UI thread.
            return Task.Run(CloseCore);
        }

        private void CloseCore()
        {
            BeginShutdown();

            SerialPort? port;
            lock (_lifecycleLock)
            {
                port = _serialPort;
                _serialPort = null;
            }

            if (port == null)
            {
                _logger.LogDebug("CloseCore called but _serialPort is already null");
                return;
            }

            try
            {
                _logger.LogDebug("Starting close sequence for port {PortName}", Config.PortName);

                // Step 1: Unsubscribe from events FIRST to prevent callbacks during disposal
                try
                {
                    port.DataReceived -= SerialPort_DataReceived;
                    port.ErrorReceived -= SerialPort_ErrorReceived;
                    _logger.LogDebug("Unsubscribed from events for port {PortName}", Config.PortName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error unsubscribing from events for port {PortName}", Config.PortName);
                }

                // Wait a bit for any in-flight event handlers to complete
                Thread.Sleep(50);

                // Step 2: Discard any buffered data to prevent blocking
                try
                {
                    if (port.IsOpen)
                    {
                        port.DiscardInBuffer();
                        port.DiscardOutBuffer();
                        _logger.LogDebug("Discarded buffers for port {PortName}", Config.PortName);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error discarding buffers for port {PortName}", Config.PortName);
                }

                // Step 3: Close. Called directly rather than through Task.Run(...).Wait(timeout):
                // the timeout never bounded anything, because a wait that gives up leaves the Close
                // running on another thread while this one proceeds to Dispose the same port.
                if (port.IsOpen)
                {
                    try
                    {
                        port.Close();
                        _logger.LogInformation("Port {PortName} closed successfully", Config.PortName);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error closing port {PortName}; forcing disposal", Config.PortName);
                    }
                }
                else
                {
                    _logger.LogDebug("Port {PortName} was already closed", Config.PortName);
                }

                _logger.LogDebug("Port {PortName} close operations completed", Config.PortName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CRITICAL error during port {PortName} close operations", Config.PortName);
            }
            finally
            {
                try
                {
                    port.Dispose();
                    _logger.LogDebug("Port {PortName} disposed successfully", Config.PortName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error disposing port {PortName} - continuing cleanup", Config.PortName);
                }

                // (A full GC.Collect + WaitForPendingFinalizers used to run here on every
                // close — tens of milliseconds of blocking that didn't help: the handle is
                // released by Dispose() above. The OS handle-release delay after close is
                // already handled by the availability-retry loop in OpenPortAsync.)

                Statistics.DisconnectedAt = DateTime.Now;
                _logger.LogInformation("Port {PortName} fully closed and resources released", Config.PortName);
            }
        }

        /// <summary>
        /// Closes and reopens the port.
        /// </summary>
        /// <returns>
        /// <c>true</c> when the port is open again; <c>false</c> when the reconnect was abandoned
        /// because the port was closed (by the user or by app shutdown) while it was in flight.
        /// </returns>
        public async Task<bool> ReconnectAsync()
        {
            await CloseAsync();
            await Task.Delay(500); // Wait longer for OS to release port resources

            // The 500 ms above is a wide-open window for a user close. Reopening past it is what
            // produced an open SerialPort that no longer appeared in _ports or in the UI. OpenAsync
            // checks the flag again, so this is belt-and-braces rather than the only guard.
            if (_teardownRequested)
            {
                return false;
            }

            // _isClosing stays true until OpenAsync has drained the old session's receive queue;
            // OpenAsync itself resets the flag for the reopening.
            return await OpenAsync();
        }

        public async Task SendDataAsync(byte[] data)
        {
            // Fail fast on a closed/closing port: taking _writeLock would otherwise succeed and the
            // write would only be rejected after the port had already been disposed underneath us.
            var writeCts = Volatile.Read(ref _writeCts)
                ?? throw new InvalidOperationException($"Port {Config.PortName} is not open");

            await _writeLock.WaitAsync(writeCts.Token);
            try
            {
                if (_serialPort?.IsOpen == true)
                {
                    await _serialPort.BaseStream.WriteAsync(data, 0, data.Length, writeCts.Token);
                    Statistics.SentBytes += data.Length;
                    Statistics.SentMessages++;
                }
                else
                {
                    throw new InvalidOperationException($"Port {Config.PortName} is not open");
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private void SerialPort_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            // Skip processing if port is being closed
            if (_isClosing)
            {
                return;
            }

            try
            {
                // Snapshot: CloseCore can null the field between the null check and the reads.
                var port = _serialPort;
                if (port?.IsOpen == true && port.BytesToRead > 0)
                {
                    var available = port.BytesToRead;
                    if (_readScratch.Length < available)
                    {
                        // Grow with headroom so frequent small bursts stop reallocating.
                        var newSize = Math.Max(available, _readScratch.Length * 2);
                        _readScratch = new byte[newSize];
                    }

                    var bytesRead = port.Read(_readScratch, 0, available);
                    if (bytesRead <= 0)
                    {
                        return;
                    }

                    Statistics.ReceivedBytes += bytesRead;
                    Statistics.ReceivedMessages++;

                    // After a garbage-data verdict the port is paused for ~1s. Drain and drop
                    // incoming chunks during that window instead of queueing overlapping
                    // validation work (the per-port decoder is not thread-safe).
                    if (Environment.TickCount64 < Volatile.Read(ref _validationPauseUntilTicks))
                    {
                        return;
                    }

                    // Hand the pump an exact-sized copy: it owns the chunk until the consumer
                    // finishes, while _readScratch is reused by the next Read on this thread.
                    var buffer = new byte[bytesRead];
                    Buffer.BlockCopy(_readScratch, 0, buffer, 0, bytesRead);

                    if (!_receiveQueue.Writer.TryWrite(buffer))
                    {
                        ReportDroppedReceiveChunk();
                    }
                }
            }
            catch (Exception ex)
            {
                // Don't log errors if we're closing
                if (!_isClosing)
                {
                    _logger.LogError(ex, "Error reading data from {PortName}", Config.PortName);
                    RaiseError(ex);
                }
            }
        }

        private void ReportDroppedReceiveChunk()
        {
            Interlocked.Increment(ref _droppedReceiveChunks);
            var now = Environment.TickCount64;
            var last = Volatile.Read(ref _lastDropLogTicks);
            if (now - last >= 5000 && Interlocked.CompareExchange(ref _lastDropLogTicks, now, last) == last)
            {
                _logger.LogWarning(
                    "Receive queue full on {PortName} (capacity {Capacity} chunks); {Dropped} chunk(s) dropped so far",
                    Config.PortName, ReceiveQueueCapacity, Interlocked.Read(ref _droppedReceiveChunks));
            }
        }

        /// <summary>
        /// Single consumer for one port's received chunks: validation and the DataReceived
        /// subscribers run here, in arrival order, off the serial driver's event thread.
        /// </summary>
        private async Task RunReceivePumpAsync()
        {
            try
            {
                var reader = _receiveQueue.Reader;
                while (await reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (reader.TryRead(out var buffer))
                    {
                        // Chunks queued by a session that has since been closed are dropped; a
                        // reconnect clears _isClosing before its reopen.
                        if (_isClosing)
                        {
                            continue;
                        }

                        try
                        {
                            // 如果有数据验证服务，先验证数据
                            if (_dataValidationService != null)
                            {
                                // Awaited inline on this pump so validation + forwarding finishes
                                // before the next chunk is processed — this keeps the per-port
                                // Decoder/StringBuilder touched by a single thread only.
                                await ProcessDataWithValidationAsync(buffer).ConfigureAwait(false);
                            }
                            else
                            {
                                // 传统处理方式
                                DataReceived?.Invoke(this, new DataReceivedEventArgs
                                {
                                    PortName = Config.PortName,
                                    Data = buffer
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            // A consumer fault must not kill the pump for the rest of the session.
                            _logger.LogError(ex, "Error processing received data for {PortName}", Config.PortName);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Receive pump for {PortName} stopped", Config.PortName);
            }
        }

        private async Task ProcessDataWithValidationAsync(byte[] buffer)
        {
            try
            {
                var validationResult = await _dataValidationService!.ValidateDataAsync(
                    buffer, Config.PortName, _parentService.GetPortTextEncoding(Config.PortName));
                
                _logger.LogTrace("Data validation for {PortName}: Valid={IsValid}, Score={Score}, Action={Action}",
                    Config.PortName, validationResult.IsValid, validationResult.QualityScore, validationResult.SuggestedAction);

                switch (validationResult.SuggestedAction)
                {
                    case ValidationAction.Normal:
                        DataReceived?.Invoke(this, new DataReceivedEventArgs
                        {
                            PortName = Config.PortName,
                            Data = buffer
                        });
                        break;

                    case ValidationAction.CleanAndProcess:
                        if (validationResult.ProcessedData != null)
                        {
                            DataReceived?.Invoke(this, new DataReceivedEventArgs
                            {
                                PortName = Config.PortName,
                                Data = validationResult.ProcessedData
                            });
                        }
                        break;

                    case ValidationAction.Discard:
                        _logger.LogDebug("Discarding invalid data from {PortName}: {Message}",
                            Config.PortName, validationResult.Message);
                        break;

                    case ValidationAction.TriggerBaudRateDetection:
                        _logger.LogWarning("Triggering baud rate detection for {PortName}: {Message}",
                            Config.PortName, validationResult.Message);
                        
                        // 触发波特率检测事件
                        _parentService.BaudRateDetectionRequested?.Invoke(_parentService, new BaudRateDetectionRequestedEventArgs
                        {
                            PortName = Config.PortName,
                            CurrentBaudRate = Config.BaudRate,
                            Reason = validationResult.Message
                        });
                        break;

                    case ValidationAction.PauseProcessing:
                        _logger.LogWarning("Pausing data processing for {PortName}: {Message}",
                            Config.PortName, validationResult.Message);

                        // Arm the ~1s cooldown handled in SerialPort_DataReceived instead of
                        // blocking this thread with Task.Delay(1000).
                        Volatile.Write(ref _validationPauseUntilTicks, Environment.TickCount64 + 1000);
                        break;
                }

                // 检查是否需要触发波特率检测
                if (await _dataValidationService.ShouldTriggerBaudRateDetectionAsync(Config.PortName))
                {
                    _parentService.BaudRateDetectionRequested?.Invoke(_parentService, new BaudRateDetectionRequestedEventArgs
                    {
                        PortName = Config.PortName,
                        CurrentBaudRate = Config.BaudRate,
                        Reason = "数据质量持续较差，建议重新检测波特率"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in data validation for {PortName}", Config.PortName);
                
                // 验证失败时，仍然发送原始数据以确保不丢失数据
                DataReceived?.Invoke(this, new DataReceivedEventArgs
                {
                    PortName = Config.PortName,
                    Data = buffer
                });
            }
        }

        private void SerialPort_ErrorReceived(object sender, SerialErrorReceivedEventArgs e)
        {
            var recoverable = SerialErrorPolicy.IsRecoverable(e.EventType);
            _logger.LogWarning("Serial error on {PortName}: {ErrorType} (recoverable: {Recoverable})",
                Config.PortName, e.EventType, recoverable);
            Statistics.ErrorCount++;
            RaiseError(new Exception($"Serial error: {e.EventType}"), recoverable);
        }

        private void RaiseError(Exception exception, bool isRecoverable = false)
        {
            ErrorOccurred?.Invoke(this, new ErrorEventArgs
            {
                PortName = Config.PortName,
                Exception = exception,
                ErrorMessage = exception.Message,
                IsRecoverable = isRecoverable
            });
        }

        public void Dispose()
        {
            try
            {
                // Stop the receive session first: mark closing (so the pump drops anything still
                // queued) and complete the channel so the pump's WaitToReadAsync finishes instead of
                // waiting forever on a disposed instance.
                BeginShutdown();
                _receiveQueue.Writer.TryComplete();

                // Dispose is the last stop for this instance, so it also shuts the door: an
                // OpenAsync still in flight must not publish a handle onto a disposed instance —
                // that handle would be an open port nothing can reach. The flag is set and the
                // handle taken under the lock; the (potentially blocking) close itself runs
                // outside it.
                SerialPort? port;
                lock (_lifecycleLock)
                {
                    _teardownRequested = true;
                    port = _serialPort;
                    _serialPort = null;
                }

                if (port != null)
                {
                    _logger.LogDebug("Disposing port {PortName}", Config.PortName);

                    // Unsubscribe from events
                    try
                    {
                        port.DataReceived -= SerialPort_DataReceived;
                        port.ErrorReceived -= SerialPort_ErrorReceived;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Error unsubscribing events during dispose for port {PortName}",
                            Config.PortName);
                    }

                    // Discard buffers before closing
                    try
                    {
                        if (port.IsOpen)
                        {
                            port.DiscardInBuffer();
                            port.DiscardOutBuffer();
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Error discarding buffers during dispose for port {PortName}",
                            Config.PortName);
                    }

                    // Try to close if still open
                    if (port.IsOpen)
                    {
                        try
                        {
                            port.Close();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Error closing port during dispose for port {PortName}",
                                Config.PortName);
                        }
                    }

                    // Dispose the port - catch known .NET SerialPort bug
                    try
                    {
                        port.Dispose();
                    }
                    catch (NullReferenceException)
                    {
                        // Known .NET bug in SerialPort.Dispose() - safe to ignore
                        _logger.LogDebug("Caught known NullReferenceException in SerialPort.Dispose() for port {PortName}",
                            Config.PortName);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Exception during port disposal for port {PortName}",
                            Config.PortName);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Exception during Dispose for port {PortName}", Config.PortName);
            }
            finally
            {
                // Stop any send that is still waiting on / inside the write lock.
                BeginShutdown();

                // Always give time for OS to fully release the handle, even if disposal threw.
                // Thread.Sleep only throws ThreadInterruptedException here (nothing interrupts this
                // thread), but the catch stays so a teardown interrupted during shutdown still runs
                // the rest of this finally block — and records why, instead of swallowing it.
                try
                {
                    Thread.Sleep(100);
                }
                catch (ThreadInterruptedException ex)
                {
                    _logger.LogDebug(ex, "Handle-release delay for {PortName} was interrupted", Config.PortName);
                }

                // _writeLock and _writeCts are deliberately NOT disposed.
                //
                // Disposing the semaphore here is what produced the ObjectDisposedException on
                // shutdown: a send that was already inside the lock (or about to call WaitAsync) hits
                // a disposed object — either on WaitAsync, or on the Release() in its finally block,
                // which no try/catch there could distinguish from a real bug. Cancelling first does
                // not help, because the loser of that race is always the straggler.
                //
                // Neither object holds an unmanaged resource in this usage (SemaphoreSlim only
                // allocates a wait handle if AvailableWaitHandle is touched, which it never is here;
                // the CancellationTokenSource never uses CancelAfter), so letting the GC collect them
                // together with the PortInstance is correct and, unlike the disposal, cannot throw.
                _ = _writeLock;
            }
        }
    }
}