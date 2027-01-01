using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Deck;

/// <summary>
/// The Num Lock toggle state a deck key bound to Num Lock shows. It reads the
/// toggle (never a keystroke) and only while a consumer wants it: the Stream
/// Deck worker asks while such a key is on a shown page. Null when the host
/// has no reading (macOS, or no Windows user-session helper yet).
/// </summary>
public sealed class NumLockState : IDisposable
{
    // Polled: no OS reports a Num Lock change without a keyboard hook, which the service never installs.
    public const int PollMs = 250;

    private const int Unknown = 0;
    private const int Off = 1;
    private const int On = 2;

    private readonly Func<CancellationToken, Task<bool?>>? _read;
    private readonly Func<CancellationToken, Task> _wait;
    private readonly object _gate = new();
    private CancellationTokenSource? _poll;
    private Task _pollTask = Task.CompletedTask;
    private int _state = Unknown;

    /// <param name="read">Reads the toggle once; null when the host has none, which makes every call a no-op.</param>
    /// <param name="wait">The pause between reads; tests step it by hand.</param>
    public NumLockState(Func<CancellationToken, Task<bool?>>? read, Func<CancellationToken, Task>? wait = null)
    {
        _read = read;
        _wait = wait ?? (ct => Task.Delay(PollMs, ct));
    }

    /// <summary>True while a poll runs.</summary>
    internal bool Polling
    {
        get { lock (_gate) { return _poll is not null; } }
    }

    /// <summary>The current or last poll; it completes once a stopped poll has exited.</summary>
    internal Task PollTask
    {
        get { lock (_gate) { return _pollTask; } }
    }

    /// <summary>Raised on the poll thread when the reading changes.</summary>
    public event Action? Changed;

    /// <summary>The last reading. It stays while nothing wants it, so a page shown again paints the last state until the first new read.</summary>
    public bool? Current => Volatile.Read(ref _state) switch { Off => false, On => true, _ => null };

    /// <summary>Starts or stops the poll. Cheap to call every tick.</summary>
    public void SetDemand(bool wanted)
    {
        if (_read is null)
        {
            return;
        }
        lock (_gate)
        {
            if (wanted == (_poll is not null))
            {
                return;
            }
            if (wanted)
            {
                _poll = new CancellationTokenSource();
                var ct = _poll.Token;
                _pollTask = Task.Run(() => PollAsync(ct));
            }
            else
            {
                _poll!.Cancel();
                _poll.Dispose();
                _poll = null;
            }
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool? value;
            try
            {
                value = await _read!(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                value = null;
            }
            if (ct.IsCancellationRequested)
            {
                return;
            }
            Publish(value);
            try
            {
                await _wait(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Stores a reading and raises Changed when it differs from the last one.</summary>
    internal void Publish(bool? value)
    {
        var next = value switch { false => Off, true => On, null => Unknown };
        if (Interlocked.Exchange(ref _state, next) != next)
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Platform.ServiceLog.Warn($"[numlock] change handler failed: {ex.Message}"); }
        }
    }

    /// <summary>Linux: the keyboard LED the desktop keeps in step with Num Lock (any keyboard lit means on); null with no keyboard LED.</summary>
    public static bool? ReadLinuxLeds(string root = "/sys/class/leds")
    {
        if (!Directory.Exists(root))
        {
            return null;
        }
        bool? on = null;
        foreach (var dir in Directory.EnumerateDirectories(root, "*::numlock"))
        {
            try
            {
                var text = File.ReadAllText(Path.Combine(dir, "brightness")).Trim();
                if (int.TryParse(text, out var brightness))
                {
                    if (brightness > 0)
                    {
                        return true;
                    }
                    on = false;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return on;
    }

    public void Dispose() => SetDemand(false);
}
