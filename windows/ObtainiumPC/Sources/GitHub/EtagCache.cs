namespace ObtainiumPC.Sources.GitHub;

/// <summary>
/// Bounded LRU store for conditional-request results (ETag + response body) used by the GitHub
/// source. A tray app runs for days and checks every tracked repository on an interval, so an
/// unbounded map would hold every release list it ever saw. The least recently used entry is
/// dropped past the capacity.
/// </summary>
public sealed class EtagCache
{
    public const int DefaultCapacity = 200;

    private sealed class Entry
    {
        public string Key = "";
        public string ETag = "";
        public string Body = "";
    }

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    // Most recently used first.
    private readonly LinkedList<Entry> _order = new();

    public EtagCache(int capacity = DefaultCapacity) => _capacity = Math.Max(1, capacity);

    public int Capacity => _capacity;

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public bool TryGet(string key, out string etag, out string body)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                etag = ""; body = "";
                return false;
            }
            _order.Remove(node);
            _order.AddFirst(node);
            etag = node.Value.ETag;
            body = node.Value.Body;
            return true;
        }
    }

    public bool TryGet(string key, out (string ETag, string Body) value)
    {
        var hit = TryGet(key, out var etag, out var body);
        value = (etag, body);
        return hit;
    }

    public void Set(string key, string etag, string body)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value.ETag = etag;
                existing.Value.Body = body;
                _order.Remove(existing);
                _order.AddFirst(existing);
            }
            else
            {
                var node = _order.AddFirst(new Entry { Key = key, ETag = etag, Body = body });
                _map[key] = node;
            }
            while (_map.Count > _capacity && _order.Last is { } last)
            {
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate) { _map.Clear(); _order.Clear(); }
    }

    /// Most recently used first, for persistence.
    public IReadOnlyList<(string Key, string ETag, string Body)> Snapshot()
    {
        lock (_gate) return _order.Select(e => (e.Key, e.ETag, e.Body)).ToList();
    }

    /// Fills the cache from a persisted snapshot, keeping the stored recency order and the capacity.
    public void Load(IEnumerable<(string Key, string ETag, string Body)> items)
    {
        foreach (var (key, etag, body) in items)
        {
            if (string.IsNullOrEmpty(key)) continue;
            Set(key, etag, body);
        }
    }
}
