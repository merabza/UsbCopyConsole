using System;
using System.Collections.Concurrent;
using System.Threading;

namespace UsbCopyConsole.Tests;

//Scripted keyboard for the receiver's Esc watcher: pressed keys are read in order, every availability check is counted
public sealed class FakeKeyboard
{
    private readonly ConcurrentQueue<ConsoleKey> _keys = new();
    private int _availabilityChecks;

    //Every availability check fails, as on a console without input
    public bool ThrowOnCheck { get; init; }

    public int AvailabilityChecks => Volatile.Read(ref _availabilityChecks);

    public bool IsEmpty => _keys.IsEmpty;

    public void Press(ConsoleKey key)
    {
        _keys.Enqueue(key);
    }

    public bool IsKeyAvailable()
    {
        Interlocked.Increment(ref _availabilityChecks);
        if (ThrowOnCheck)
        {
            throw new InvalidOperationException("Console input is not available");
        }

        return !_keys.IsEmpty;
    }

    public ConsoleKeyInfo ReadKey()
    {
        if (!_keys.TryDequeue(out ConsoleKey key))
        {
            throw new InvalidOperationException("No key was pressed");
        }

        return new ConsoleKeyInfo('\0', key, false, false, false);
    }
}
