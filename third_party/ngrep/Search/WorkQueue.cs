namespace Ngrep.Search;

/// <summary>
/// Work that produces more work, shared by a fixed number of workers. Each worker has its own stack. It takes
/// the newest item from it, and when it is empty it takes the oldest item of another worker, which is the one
/// most likely to be a whole directory. Workers start when there is something for them to take, so a small
/// tree does not pay for threads it has no use for.
/// </summary>
internal sealed class WorkQueue<T>
{
    private readonly Stack[] _stacks;
    private readonly Action<int> _worker;
    private readonly object _sleep = new();
    private int _sleeping;
    private int _started = 1;
    private int _running;

    // One more than the items until Run, so that workers which finish the first items do not end the queue
    // while the caller is still pushing.
    private int _pending = 1;
    private int _done;
    private int _halted;
    private Exception? _failure;

    /// <param name="workers">The caller is worker 0 and the others run on the pool.</param>
    /// <param name="worker">Takes items for its index until <see cref="Take"/> returns false.</param>
    public WorkQueue(int workers, Action<int> worker)
    {
        _worker = worker;
        _stacks = new Stack[workers];
        for (var i = 0; i < workers; i++)
        {
            _stacks[i] = new Stack();
        }
    }

    /// <summary>Set by <see cref="Stop"/>. The items that are left are not taken.</summary>
    public bool Halted => Volatile.Read(ref _halted) != 0;

    /// <summary>Runs worker 0 on this thread and returns when every worker has returned.</summary>
    public void Run()
    {
        Finish();
        Work(0);

        // Only a running worker starts another one, so once this is zero it stays zero.
        lock (_sleep)
        {
            while (Volatile.Read(ref _running) > 0)
            {
                Monitor.Wait(_sleep);
            }
        }

        if (_failure != null)
        {
            throw _failure;
        }
    }

    public void Push(int worker, T item)
    {
        Interlocked.Increment(ref _pending);
        var backlog = _stacks[worker].Push(item) > 1;

        // Pairs with the barrier in Sleep: either this sees the sleeper, or the sleeper sees the item.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _sleeping) > 0)
        {
            lock (_sleep)
            {
                Monitor.Pulse(_sleep);
            }
        }
        else if (backlog && Volatile.Read(ref _started) < _stacks.Length)
        {
            StartWorker();
        }
    }

    /// <summary>Every item that is taken has to be finished with <see cref="Finish"/>, after the items it leads to are pushed.</summary>
    public bool Take(int worker, out T item)
    {
        var spin = new SpinWait();
        while (Volatile.Read(ref _done) == 0)
        {
            if (_stacks[worker].TryPop(out item) || TrySteal(worker, out item))
            {
                return true;
            }

            if (!spin.NextSpinWillYield)
            {
                spin.SpinOnce();
                continue;
            }

            Sleep();
            spin = new SpinWait();
        }

        item = default!;
        return false;
    }

    public void Finish()
    {
        if (Interlocked.Decrement(ref _pending) == 0)
        {
            Complete();
        }
    }

    public void Stop()
    {
        Volatile.Write(ref _halted, 1);
        Complete();
    }

    public void Fail(Exception ex)
    {
        Interlocked.CompareExchange(ref _failure, ex, null);
        Stop();
    }

    private void StartWorker()
    {
        var index = Interlocked.Increment(ref _started) - 1;
        if (index >= _stacks.Length)
        {
            return;
        }

        Interlocked.Increment(ref _running);
        _ = Task.Run(() =>
        {
            Work(index);
            lock (_sleep)
            {
                Interlocked.Decrement(ref _running);
                Monitor.PulseAll(_sleep);
            }
        });
    }

    private void Work(int index)
    {
        try
        {
            _worker(index);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private bool TrySteal(int worker, out T item)
    {
        for (var i = 1; i < _stacks.Length; i++)
        {
            if (_stacks[(worker + i) % _stacks.Length].TrySteal(out item))
            {
                return true;
            }
        }

        item = default!;
        return false;
    }

    private void Sleep()
    {
        lock (_sleep)
        {
            _sleeping++;
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _done) == 0 && !Array.Exists(_stacks, static stack => stack.Count > 0))
            {
                Monitor.Wait(_sleep);
            }

            _sleeping--;
        }
    }

    private void Complete()
    {
        Volatile.Write(ref _done, 1);
        lock (_sleep)
        {
            Monitor.PulseAll(_sleep);
        }
    }

    /// <summary>A ring buffer under its own lock, which only a thief ever contends for.</summary>
    private sealed class Stack
    {
        private readonly object _gate = new();
        private T[] _items = new T[64];
        private int _first;
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public int Push(T item)
        {
            lock (_gate)
            {
                if (_count == _items.Length)
                {
                    var grown = new T[_items.Length * 2];
                    _items.AsSpan(_first).CopyTo(grown);
                    _items.AsSpan(0, _first).CopyTo(grown.AsSpan(_items.Length - _first));
                    _items = grown;
                    _first = 0;
                }

                _items[(_first + _count) & (_items.Length - 1)] = item;
                Volatile.Write(ref _count, _count + 1);
                return _count;
            }
        }

        public bool TryPop(out T item)
        {
            if (Count == 0)
            {
                item = default!;
                return false;
            }

            lock (_gate)
            {
                return TryTake((_first + _count - 1) & (_items.Length - 1), fromStart: false, out item);
            }
        }

        public bool TrySteal(out T item)
        {
            if (Count == 0)
            {
                item = default!;
                return false;
            }

            lock (_gate)
            {
                return TryTake(_first, fromStart: true, out item);
            }
        }

        private bool TryTake(int index, bool fromStart, out T item)
        {
            if (_count == 0)
            {
                item = default!;
                return false;
            }

            item = _items[index];
            _items[index] = default!;
            _first = fromStart ? (_first + 1) & (_items.Length - 1) : _first;
            Volatile.Write(ref _count, _count - 1);
            return true;
        }
    }
}
