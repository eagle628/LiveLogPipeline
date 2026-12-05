namespace LiveLogPipeline.Internal;

internal sealed class LiveLogScopeContext
{
    private readonly AsyncLocal<ScopeToken?> _current = new();
    private long _nextScopeId;

    public ScopeToken CreateScope()
    {
        var token = new ScopeToken(
            Interlocked.Increment(ref _nextScopeId),
            GetActiveToken(),
            this);
        _current.Value = token;
        return token;
    }

    public long? CurrentScopeId => GetActiveToken()?.ScopeId;

    private ScopeToken? GetActiveToken()
    {
        var token = _current.Value;
        while (token is not null && !token.IsActive)
        {
            token = token.Parent;
        }

        return token;
    }

    private void Release(ScopeToken token)
    {
        if (!token.TryDeactivate())
        {
            return;
        }

        if (ReferenceEquals(_current.Value, token))
        {
            _current.Value = token.Parent;
        }
    }

    internal sealed class ScopeToken : IDisposable
    {
        private readonly LiveLogScopeContext _owner;
        private int _isActive = 1;

        public ScopeToken(
            long scopeId,
            ScopeToken? parent,
            LiveLogScopeContext owner)
        {
            ScopeId = scopeId;
            Parent = parent;
            _owner = owner;
        }

        public long ScopeId { get; }
        public ScopeToken? Parent { get; }
        public bool IsActive => Volatile.Read(ref _isActive) != 0;

        public bool TryDeactivate()
        {
            return Interlocked.Exchange(ref _isActive, 0) != 0;
        }

        public void Dispose()
        {
            _owner.Release(this);
        }
    }
}
