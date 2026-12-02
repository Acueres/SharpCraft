using SDL;
using SharpCraft.Graphics;

namespace Tests;

internal sealed unsafe class FakeBufferDevice : IGpuBufferDevice
{
    internal readonly record struct BufferInfo(nint Handle, uint Bytes, SDL_GPUBufferUsageFlags Usage);
    internal readonly record struct TransferBufferInfo(nint Handle, uint Bytes, SDL_GPUTransferBufferUsage Usage);

    private readonly Dictionary<nint, BufferInfo> live = [];
    private readonly Dictionary<nint, TransferBufferInfo> liveTransferBuffers = [];
    private nint nextHandle = 1;
    private int creationAttempts;

    public int? FailOnCreation { get; init; }
    public List<BufferInfo> Created { get; } = [];
    public HashSet<nint> Released { get; } = [];
    public int LiveCount => live.Count;
    public long LiveBytes => live.Values.Sum(buffer => buffer.Bytes);
    public List<TransferBufferInfo> CreatedTransferBuffers { get; } = [];
    public HashSet<nint> ReleasedTransferBuffers { get; } = [];
    public int LiveTransferBufferCount => liveTransferBuffers.Count;
    public long LiveTransferBufferBytes => liveTransferBuffers.Values.Sum(buffer => buffer.Bytes);

    public SDL_GPUBuffer* CreateBuffer(SDL_GPUBufferCreateInfo* info)
    {
        if (++creationAttempts == FailOnCreation)
            throw new InvalidOperationException("Injected buffer creation failure.");

        if (info == null || info->size == 0)
            throw new InvalidOperationException("Invalid buffer description.");

        var buffer = new BufferInfo(nextHandle++, info->size, info->usage);
        live.Add(buffer.Handle, buffer);
        Created.Add(buffer);
        return (SDL_GPUBuffer*)buffer.Handle;
    }

    public void ReleaseBuffer(SDL_GPUBuffer* buffer)
    {
        nint handle = (nint)buffer;
        if (!live.Remove(handle) || !Released.Add(handle))
            throw new InvalidOperationException("Buffer is foreign or already released.");
    }

    public SDL_GPUTransferBuffer* CreateTransferBuffer(SDL_GPUTransferBufferCreateInfo* info)
    {
        if (++creationAttempts == FailOnCreation)
            throw new InvalidOperationException("Injected buffer creation failure.");

        if (info == null || info->size == 0)
            throw new InvalidOperationException("Invalid transfer buffer description.");

        var buffer = new TransferBufferInfo(nextHandle++, info->size, info->usage);
        liveTransferBuffers.Add(buffer.Handle, buffer);
        CreatedTransferBuffers.Add(buffer);
        return (SDL_GPUTransferBuffer*)buffer.Handle;
    }

    public void ReleaseTransferBuffer(SDL_GPUTransferBuffer* buffer)
    {
        nint handle = (nint)buffer;
        if (!liveTransferBuffers.Remove(handle) || !ReleasedTransferBuffers.Add(handle))
            throw new InvalidOperationException("Transfer buffer is foreign or already released.");
    }

    public bool IsLive(SDL_GPUBuffer* buffer) => live.ContainsKey((nint)buffer);
    public bool IsLive(SDL_GPUTransferBuffer* buffer) => liveTransferBuffers.ContainsKey((nint)buffer);
}
