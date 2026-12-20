using System.IO.MemoryMappedFiles;

namespace GameTestApp;

/// <summary>
/// Owns the named file mapping of the state side channel and publishes <see cref="GameStateBlock"/> into it
/// under the sequence lock described there. The game mutates <see cref="State"/> and calls <see cref="Publish"/>.
/// </summary>
internal sealed unsafe class StateChannel : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly GameStateBlock* _shared;
    private GameStateBlock _state;

    public StateChannel(int processId)
    {
        _file = MemoryMappedFile.CreateNew(GameStateBlock.MappingName(processId), sizeof(GameStateBlock));
        _view = _file.CreateViewAccessor(0, sizeof(GameStateBlock));
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _shared = (GameStateBlock*)(pointer + _view.PointerOffset);
        _state.Magic = GameStateBlock.MagicValue;
        _state.Version = GameStateBlock.CurrentVersion;
        _state.QpcFrequency = System.Diagnostics.Stopwatch.Frequency;
    }

    public ref GameStateBlock State => ref _state;

    public void Publish()
    {
        var sequence = _shared->Sequence + 1; // odd: a write is in progress
        Volatile.Write(ref _shared->Sequence, sequence);
        Interlocked.MemoryBarrier();
        _state.Sequence = sequence;
        *_shared = _state;
        Interlocked.MemoryBarrier();
        Volatile.Write(ref _shared->Sequence, sequence + 1);
    }

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}
