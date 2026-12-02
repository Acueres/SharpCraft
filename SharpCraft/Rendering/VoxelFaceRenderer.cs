using SharpCraft.AssetProcessing;
using SharpCraft.Graphics;
using SharpCraft.Diagnostics;
using SharpCraft.Graphics.Resources;
using SharpCraft.World.Chunks;
using SharpCraft.SharpMath;
using SharpCraft.View;
using SharpCraft.World.Meshing;

using System.Numerics;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SDL;
using static SDL.SDL3;

namespace SharpCraft.Rendering;

internal unsafe class VoxelFaceRenderer(GpuDevice device, GpuUploader uploader,
    TextureArray textureArray, GraphicsShader shader, MeshSink meshSink, SubmissionTracker submissionTracker, FrameProfiler profiler) : IDisposable
{
    private record Retirement(GpuAllocation Allocation, Arena Arena, ulong SubmissionId);

    private readonly record struct DrawCommandRange(uint CommandFirst, uint CommandCount, uint FaceCount);
    
    private readonly record struct CullingCounts(uint OpaqueCount, uint TransparentCount, int ResidentCount, int VisibleChunks);

    private readonly record struct DrawBatch(Page Page, DrawCommandRange Range);
    
    
    private readonly Sampler sampler = Sampler.CreateNearestRepeat(device);
    
    private readonly BlockFacePipeline opaquePipeline = BlockFacePipeline.CreateOpaque(device, shader.Vertex, shader.Fragment);
    private readonly BlockFacePipeline transparentPipeline = BlockFacePipeline.CreateTransparent(device, shader.Vertex, shader.Fragment);

    private const float LocalCenter = Chunk.Last * 0.5f;
    private const float Radius = Chunk.HalfSize * MathUtilities.SquareRootOfThree;

    private const uint PageFaceCapacity = 1 << 23;
    private const uint PageSlotCapacity = 1 << 15;
    private const uint MaxUploadFacesPerFrame = 1 << 17;
    
    private static readonly uint CommandBytes = (uint)sizeof(SDL_GPUIndirectDrawCommand);
    
    private readonly Arena opaqueArena = new(PageFaceCapacity, PageSlotCapacity, device);
    private readonly Arena transparentArena = new(PageFaceCapacity, PageSlotCapacity, device);
    
    private readonly Dictionary<Vec3<int>, MeshEntry> meshCache = [];
    private readonly Queue<Retirement> retirements = [];
    private long retiringBytes;
    
    private readonly Dictionary<Page, List<GpuAllocation>> visibleOpaqueAllocationsPerPage = [];
    private readonly List<DrawBatch> visibleOpaqueCommandRanges = [];
    
    private readonly List<(float Distance, MeshEntry Mesh)> visibleTransparentMeshes = [];
    private readonly List<DrawBatch> visibleTransparentCommandRanges = [];
    
    private readonly List<SDL_GPUIndirectDrawCommand> visibleCommands = [];
    private bool commandsModified;

    public void Update(Camera camera)
    {
        long started = Stopwatch.GetTimestamp();

        ResetVisibility();
        
        var cullingCounts = CollectVisibleMeshes(camera);

        profiler.Timings.CullingMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        started = Stopwatch.GetTimestamp();
        
        BuildOpaqueCommands();
        BuildTransparentCommands();

        profiler.Timings.AssemblyMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        profiler.Rendering.ResidentChunks = cullingCounts.ResidentCount;
        profiler.Rendering.VisibleChunks = cullingCounts.VisibleChunks;

        profiler.Rendering.OpaqueFaces = cullingCounts.OpaqueCount;
        profiler.Rendering.TransparentFaces = cullingCounts.TransparentCount;
    }

    private void ResetVisibility()
    {
        commandsModified = true;

        visibleCommands.Clear();

        visibleOpaqueCommandRanges.Clear();
        foreach (var allocations in visibleOpaqueAllocationsPerPage.Values)
        {
            allocations.Clear();
        }

        visibleTransparentCommandRanges.Clear();
        visibleTransparentMeshes.Clear();
    }

    private CullingCounts CollectVisibleMeshes(Camera camera)
    {
        uint opaqueCount = 0;
        uint transparentCount = 0;
        int residentCount = 0;
        int visibleChunks = 0;
        
        foreach (var (index, mesh) in meshCache)
        {
            residentCount++;

            var relativeIndex = (index - camera.Index) * Chunk.Size;
            var relativePosition = new Vector3(relativeIndex.X, relativeIndex.Y, relativeIndex.Z);
            relativePosition -= camera.LocalPosition;

            Vector3 boundsCenter = relativePosition + new Vector3(LocalCenter);
            if (!camera.Frustum.Intersects(new CubeBound(boundsCenter, Chunk.HalfSize))) continue;

            opaqueCount += mesh.OpaqueCount;
            transparentCount += mesh.TransparentCount;

            if (mesh is { OpaqueCount: 0, TransparentCount: 0 }) continue;

            visibleChunks++;

            foreach (var allocation in mesh.OpaqueAllocations)
            {
                if (allocation.CpuAllocation.Count == 0) continue;

                if (!visibleOpaqueAllocationsPerPage.TryGetValue(allocation.Page, out var opaqueAllocations))
                {
                    visibleOpaqueAllocationsPerPage[allocation.Page] = [allocation];
                }
                else
                {
                    opaqueAllocations.Add(allocation);
                }
            }

            if (mesh.TransparentCount > 0)
            {
                float distanceToCenterSquared = boundsCenter.LengthSquared();
                visibleTransparentMeshes.Add((distanceToCenterSquared, mesh));
            }
        }

        return new CullingCounts(opaqueCount, transparentCount, residentCount, visibleChunks);
    }

    private void BuildOpaqueCommands()
    {
        foreach (var (page, allocations) in visibleOpaqueAllocationsPerPage)
        {
            if (allocations.Count == 0)
            {
                visibleOpaqueAllocationsPerPage.Remove(page);
                continue;
            }

            uint commandFirst = (uint)visibleCommands.Count;
            uint faceCount = 0;
            uint commandCount = 0;

            foreach (var allocation in allocations)
            {
                faceCount += allocation.CpuAllocation.Count;
                commandCount++;

                var command = CreateDrawCommand(allocation);
                visibleCommands.Add(command);
            }

            DrawCommandRange range = new(commandFirst, commandCount, faceCount);

            visibleOpaqueCommandRanges.Add(new DrawBatch(page, range));
        }
    }

    private void BuildTransparentCommands()
    {
        var transparentOrdered = visibleTransparentMeshes
            .OrderByDescending(x => x.Distance);
        var transparentAllocations = new Queue<GpuAllocation>(transparentOrdered
            .SelectMany(x => x.Mesh.TransparentAllocations));

        while (transparentAllocations.TryPeek(out var allocation))
        {
            var page = allocation.Page;
            uint commandFirst = (uint)visibleCommands.Count;
            uint faceCount = 0;
            uint commandCount = 0;

            do
            {
                transparentAllocations.Dequeue();

                faceCount += allocation.CpuAllocation.Count;
                commandCount++;

                var command = CreateDrawCommand(allocation);
                visibleCommands.Add(command);
            } while (transparentAllocations.TryPeek(out allocation) && allocation.Page == page);

            DrawCommandRange range = new(commandFirst, commandCount, faceCount);

            visibleTransparentCommandRanges.Add(new DrawBatch(page, range));
        }
    }

    private static SDL_GPUIndirectDrawCommand CreateDrawCommand(GpuAllocation allocation)
    {
        return new SDL_GPUIndirectDrawCommand
        {
            num_vertices = 6,
            num_instances = allocation.CpuAllocation.Count,
            first_vertex = 0,
            first_instance = allocation.CpuAllocation.First
        };
    }

    public void Prepare()
    {
        if (!commandsModified) return;
        
        uploader.Upload(CollectionsMarshal.AsSpan(visibleCommands));
        commandsModified = false;
    }

    public bool ProcessMeshUpdates()
    {
        uint uploadedFaceCount = 0;
        bool cacheChanged = false;
        long started = Stopwatch.GetTimestamp();

        while (meshSink.TryPeekMesh(out var meshUpdate))
        {
            var updateFaceCount = meshUpdate.Opaque.Length + meshUpdate.Transparent.Length;

            if (updateFaceCount + uploadedFaceCount > MaxUploadFacesPerFrame)
                break;

            if (!meshSink.TryDequeueMesh()) continue;

            bool entryExists = meshCache.TryGetValue(meshUpdate.Index, out var meshEntry);

            if (meshUpdate.State == MeshUpdateState.Obsolete)
            {
                if (!entryExists) continue;

                meshCache.Remove(meshUpdate.Index);
                RetireMesh(meshEntry!);
                cacheChanged = true;
                continue;
            }
            
            if (updateFaceCount == 0)
            {
                if (entryExists)
                {
                    meshCache.Remove(meshUpdate.Index);
                    RetireMesh(meshEntry!);
                    cacheChanged = true;
                }
                continue;
            }

            var opaqueAllocations = new List<GpuAllocation>();
            var transparentAllocations = new List<GpuAllocation>();
            try
            {
                opaqueAllocations = opaqueArena.Allocate(meshUpdate.Opaque);
                transparentAllocations = transparentArena.Allocate(meshUpdate.Transparent);

                int opaqueCount = 0;
                foreach (var opaqueAllocation in opaqueAllocations)
                {
                    var slotRecord = new SlotRecord(meshUpdate.Index, new Vector3(LocalCenter), Radius);
                    Upload(opaqueAllocation,
                        meshUpdate.Opaque.AsSpan().Slice(opaqueCount, (int)opaqueAllocation.CpuAllocation.Count),
                        slotRecord);

                    opaqueCount += (int)opaqueAllocation.CpuAllocation.Count;
                }

                int transparentCount = 0;
                foreach (var transparentAllocation in transparentAllocations)
                {
                    var slotRecord = new SlotRecord(meshUpdate.Index, new Vector3(LocalCenter), Radius);
                    Upload(transparentAllocation,
                        meshUpdate.Transparent.AsSpan()
                            .Slice(transparentCount, (int)transparentAllocation.CpuAllocation.Count),
                        slotRecord);

                    transparentCount += (int)transparentAllocation.CpuAllocation.Count;
                }

                meshCache[meshUpdate.Index] = new MeshEntry(opaqueAllocations, transparentAllocations,
                    (uint)meshUpdate.Opaque.Length, (uint)meshUpdate.Transparent.Length);

                uploadedFaceCount += (uint)updateFaceCount;

                cacheChanged = true;
            }
            catch
            {
                ReleaseAllocations(opaqueAllocations, transparentAllocations);
                throw;
            }

            if (entryExists)
            {
                RetireMesh(meshEntry!);
            }
        }

        opaqueArena.ReclaimMemory();
        transparentArena.ReclaimMemory();

        profiler.TerrainMemory = new TerrainMemoryStatistics(
            opaqueArena.GetStatistics(), transparentArena.GetStatistics(),
            retirements.Count, retiringBytes,
            meshSink.QueuedUpdates, meshSink.QueuedFaces * sizeof(VoxelFace),
            uploader.StagingBuffersInFlight, uploader.StagingBufferCount, uploader.StagingReservedBytes);
        profiler.Timings.RendererMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        return cacheChanged;
    }

    public void ReleaseRetired()
    {
        long started = Stopwatch.GetTimestamp();
        int count = retirements.Count;
        
        for (int i = 0; i < count; i++)
        {
            var retirement = retirements.Peek();

            if (retirement.SubmissionId > submissionTracker.CompletedId)
            {
                break;
            }
            
            retirements.Dequeue();
            retirement.Arena.Release(retirement.Allocation);
            retiringBytes -= ReservedBytes(retirement.Allocation);
        }

        profiler.Timings.RendererMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private void RetireMesh(MeshEntry meshEntry)
    {
        foreach (var opaqueAllocation in meshEntry.OpaqueAllocations)
        {
            var retirement = new Retirement(opaqueAllocation, opaqueArena, submissionTracker.LastSubmittedId);
            retirements.Enqueue(retirement);
            retiringBytes += ReservedBytes(opaqueAllocation);
        }

        foreach (var transparentAllocation in meshEntry.TransparentAllocations)
        {
            var retirement = new Retirement(transparentAllocation, transparentArena, submissionTracker.LastSubmittedId);
            retirements.Enqueue(retirement);
            retiringBytes += ReservedBytes(transparentAllocation);
        }
    }

    // Space returned to the arena once the GPU is done with it
    private static long ReservedBytes(GpuAllocation allocation) =>
        allocation.CpuAllocation.Capacity * sizeof(VoxelFace) + sizeof(SlotRecord);

    private void ReleaseAllocations(List<GpuAllocation> opaqueAllocations, List<GpuAllocation> transparentAllocations)
    {
        foreach (var opaqueAllocation in opaqueAllocations)
        {
            opaqueArena.Release(opaqueAllocation);
        }

        foreach (var transparentAllocation in transparentAllocations)
        {
            transparentArena.Release(transparentAllocation);
        }
    }

    private void Upload(GpuAllocation allocation, ReadOnlySpan<VoxelFace> faces, SlotRecord slotRecord)
    {
        long started = Stopwatch.GetTimestamp();

        uploader.Upload(allocation.Page.FaceBuffer, faces, allocation.CpuAllocation.First,
            allocation.Page.SlotBuffer, slotRecord, allocation.SlotId);

        profiler.Timings.TerrainUploadMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    public void Draw(
        SDL_GPUCommandBuffer* commandBuffer,
        SDL_GPURenderPass* renderPass,
        Matrix4x4 mvp, Vec3<int> cameraPositionIndex, Vector3 cameraLocalPosition)
    {
        // Upload camera buffer
        CameraUniformGpu uniform = new()
        {
            Mvp = mvp,
            ChunkX = cameraPositionIndex.X,
            ChunkY = cameraPositionIndex.Y,
            ChunkZ = cameraPositionIndex.Z,
            LocalPosition = cameraLocalPosition
        };

        SDL_PushGPUVertexUniformData(
            commandBuffer,
            0,
            (nint)(&uniform),
            (uint)sizeof(CameraUniformGpu)
        );

        // Upload texture
        SDL_GPUTextureSamplerBinding textureBinding = new()
        {
            texture = textureArray.Handle,
            sampler = sampler.Handle
        };

        SDL_BindGPUFragmentSamplers(
            renderPass,
            0,
            &textureBinding,
            1
        );

        // Draw opaque
        GpuDevice.BeginGpuPass(commandBuffer, GpuPass.Opaque);
        SDL_BindGPUGraphicsPipeline(renderPass, opaquePipeline.Handle);

        var (submittedOpaqueFaces, submittedOpaqueCommands) =
            DrawBatches(visibleOpaqueCommandRanges, renderPass);

        GpuDevice.EndGpuPass(commandBuffer);

        profiler.Rendering.SubmittedOpaqueFaces = submittedOpaqueFaces;
        profiler.Rendering.SubmittedOpaqueCommands = submittedOpaqueCommands;
        profiler.Rendering.OpaqueDrawCalls += visibleOpaqueCommandRanges.Count;

        //Draw transparent
        GpuDevice.BeginGpuPass(commandBuffer, GpuPass.Transparent);
        SDL_BindGPUGraphicsPipeline(renderPass, transparentPipeline.Handle);

        var (submittedTransparentFaces, submittedTransparentCommands) =
            DrawBatches(visibleTransparentCommandRanges, renderPass);

        GpuDevice.EndGpuPass(commandBuffer);

        profiler.Rendering.SubmittedTransparentFaces = submittedTransparentFaces;
        profiler.Rendering.SubmittedTransparentCommands = submittedTransparentCommands;
        profiler.Rendering.TransparentDrawCalls += visibleTransparentCommandRanges.Count;
    }

    private (uint Faces, uint Commands) DrawBatches(List<DrawBatch> batches,
        SDL_GPURenderPass* renderPass)
    {
        uint submittedFaces = 0;
        uint submittedCommands = 0;
        foreach (var (page, range) in batches)
        {
            BindBuffers(renderPass, page.FaceBuffer, page.SlotBuffer);

            SDL_DrawGPUPrimitivesIndirect(renderPass, uploader.DrawCommandBufferHandle,
                range.CommandFirst * CommandBytes, range.CommandCount);

            submittedFaces += range.FaceCount;
            submittedCommands += range.CommandCount;
            profiler.Rendering.TerrainDrawCalls++;
        }

        return (submittedFaces, submittedCommands);
    }

    private static void BindBuffers(SDL_GPURenderPass* renderPass, BlockFaceBuffer faceBuffer, SlotRecordBuffer slotBuffer)
    {
        SDL_GPUBufferBinding vertexBinding = new()
        {
            buffer = faceBuffer.Handle,
            offset = 0
        };

        SDL_BindGPUVertexBuffers(renderPass, 0, &vertexBinding, 1);
        
        SDL_GPUBuffer** buffers = stackalloc SDL_GPUBuffer*[1];
        buffers[0] = slotBuffer.Handle;
        
        SDL_BindGPUVertexStorageBuffers(renderPass, 0, buffers, 1);
    }

    private bool disposed;

    public void Dispose()
    {
        if (disposed) return;
        
        opaqueArena.Dispose();
        transparentArena.Dispose();
        
        opaquePipeline.Dispose();
        
        transparentPipeline.Dispose();
        
        sampler.Dispose();
        
        disposed = true;
    }
}
