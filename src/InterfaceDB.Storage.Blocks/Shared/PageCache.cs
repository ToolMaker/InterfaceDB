namespace InterfaceDB.Engine.Storage.Records;

// Immutable file offsets are valid identities for the life of these append-only
// files. Eviction removes the reference without recycling an active reader's page.
internal interface IPageCache<T> where T : class
{
    bool TryGet(long offset, out T page);
    void Add(long offset, T page, int charge);
    int Bytes { get; }
    void Clear();
}

internal sealed class PageCache<T>(int capacity) : IPageCache<T> where T : class
{
    private readonly record struct Entry(long Offset, T Page, int Charge);
    private readonly Dictionary<long, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _lru = new();
    private readonly Lock _sync = new();
    private int _bytes;
    public int Bytes { get { lock (_sync) return _bytes; } }

    public bool TryGet(long offset, out T page)
    {
        if (capacity != 0)
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(offset, out var node))
                {
                    if (node != _lru.Last)
                    {
                        _lru.Remove(node);
                        _lru.AddLast(node);
                    }
                    page = node.Value.Page;
                    return true;
                }
            }
        }
        page = null!;
        return false;
    }

    public void Add(long offset, T page, int charge)
    {
        if (charge > capacity) return;
        lock (_sync)
        {
            // Concurrent misses can fetch the same immutable page. Charge once.
            if (_entries.ContainsKey(offset)) return;
            while (_bytes + charge > capacity)
            {
                var first = _lru.First!;
                _entries.Remove(first.Value.Offset);
                _bytes -= first.Value.Charge;
                _lru.RemoveFirst();
            }
            _entries.Add(offset, _lru.AddLast(new Entry(offset, page, charge)));
            _bytes += charge;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _lru.Clear();
            _bytes = 0;
        }
    }
}
