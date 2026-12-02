using SDL;

using SharpCraft.Platform;

namespace SharpCraft.Graphics.Resources;

internal unsafe class DrawCommandTransferBuffer(uint capacity, GpuDevice device) : IDisposable
{
    public SDL_GPUTransferBuffer* Handle => buffer;

    private SDL_GPUTransferBuffer* buffer = CreateBuffer(capacity, device);
    
    private uint capacity = capacity;

    public void EnsureSize(uint count)
    {
        if (count > capacity)
        {
            uint newCapacity = Math.Max(capacity, 1);
            
            while (newCapacity < count)
            {
                newCapacity *= 2;
            }
            
            var newBuffer = CreateBuffer(newCapacity, device);
            
            device.ReleaseTransferBuffer(buffer);
            
            buffer = newBuffer;
            capacity = newCapacity;
        }
    }
    
    private static SDL_GPUTransferBuffer* CreateBuffer(uint capacity, IGpuBufferDevice device)
    {
        if (capacity == 0)
        {
            throw new ArgumentException("Capacity must be greater than zero.");
        }
        
        SDL_GPUTransferBufferCreateInfo transferBufferInfo = new()
        {
            usage = SDL_GPUTransferBufferUsage.SDL_GPU_TRANSFERBUFFERUSAGE_UPLOAD,
            size = checked(capacity * (uint)sizeof(SDL_GPUIndirectDrawCommand))
        };

        var buffer = device.CreateTransferBuffer(&transferBufferInfo);
        if (buffer == null)
        {
            SdlRuntime.Throw("Failed to create draw command transfer buffer");
        }

        return buffer;
    }

    private bool disposed;
    public void Dispose()
    {
        if (disposed) return;

        device.ReleaseTransferBuffer(buffer);

        disposed = true;
    }
}