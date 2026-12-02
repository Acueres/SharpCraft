using SDL;

using SharpCraft.Platform;

namespace SharpCraft.Graphics.Resources;

internal unsafe class DrawCommandBuffer(uint capacity, GpuDevice device) : IDisposable
{
    public SDL_GPUBuffer* Handle => buffer;

    private SDL_GPUBuffer* buffer = CreateBuffer(capacity, device);
    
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
            
            device.ReleaseBuffer(buffer);
            
            buffer = newBuffer;
            capacity = newCapacity;
        }
    }
    
    private static SDL_GPUBuffer* CreateBuffer(uint capacity, IGpuBufferDevice device)
    {
        if (capacity == 0)
        {
            throw new ArgumentException("Capacity must be greater than zero.");
        }
        
        SDL_GPUBufferCreateInfo drawCommandBufferInfo = new()
        {
            usage = SDL_GPUBufferUsageFlags.SDL_GPU_BUFFERUSAGE_INDIRECT,
            size = checked(capacity * (uint)sizeof(SDL_GPUIndirectDrawCommand))
        };

        var buffer = device.CreateBuffer(&drawCommandBufferInfo);
        if (buffer == null)
        {
            SdlRuntime.Throw("Failed to create draw command buffer");
        }

        return buffer;
    }

    private bool disposed;
    public void Dispose()
    {
        if (disposed) return;

        device.ReleaseBuffer(buffer);

        disposed = true;
    }
}