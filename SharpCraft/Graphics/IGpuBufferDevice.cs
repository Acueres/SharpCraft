using SDL;

namespace SharpCraft.Graphics;

// Buffer ownership used by arenas
internal unsafe interface IGpuBufferDevice
{
    SDL_GPUBuffer* CreateBuffer(SDL_GPUBufferCreateInfo* info);
    SDL_GPUTransferBuffer* CreateTransferBuffer(SDL_GPUTransferBufferCreateInfo* info);
    void ReleaseBuffer(SDL_GPUBuffer* buffer);
    void ReleaseTransferBuffer(SDL_GPUTransferBuffer* buffer);
}
