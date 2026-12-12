using SharpCraft.World.Blocks;
using SharpCraft.SharpMath;
using SharpCraft.Rendering;
using SharpCraft.World.Chunks;
using SharpCraft.World.Lighting;

namespace SharpCraft.World.Meshing;

internal class ChunkMesher(BlockRegistry blockRegistry)
{
    public (VoxelFace[] Opaque, VoxelFace[] Transparent) Build(Chunk chunk, in NeighborSet neighbors)
    {
        const byte offsetValue = (byte)(VoxelDimension.Full - 1);
        var xPosOffsetValue = new Vec3<byte>(offsetValue, 0, 0);
        var yPosOffsetValue = new Vec3<byte>(0, offsetValue, 0);
        var zPosOffsetValue = new Vec3<byte>(0, 0, offsetValue);
        
        List<VoxelFace> opaque = [];
        List<VoxelFace> transparent = [];

        foreach ((Vec3<byte> blockIndex, FacesState visibleFaces) in chunk.GetVisibleBlocks(neighbors))
        {
            int x = blockIndex.X;
            int y = blockIndex.Y;
            int z = blockIndex.Z;

            FacesData<LightValue> lightValues = chunk.Light!.GetFacesLight(visibleFaces, neighbors, x, y, z);
            Block block = chunk[x, y, z];
            bool isTransparent = blockRegistry.IsTransparent(block);
            var target = isTransparent ? transparent : opaque;

            foreach (FaceDirection face in visibleFaces.GetFaces())
            {
                Vec3<byte> offset = face switch
                {
                    FaceDirection.XPos => xPosOffsetValue,
                    FaceDirection.YPos => yPosOffsetValue,
                    FaceDirection.ZPos => zPosOffsetValue,
                    _ => Vec3<byte>.Zero
                };

                LightValue light = lightValues.GetValue(face);

                var anchor = new Vec3<byte>(
                    (byte)(blockIndex.X * (byte)VoxelDimension.Full),
                    (byte)(blockIndex.Y * (byte)VoxelDimension.Full),
                    (byte)(blockIndex.Z * (byte)VoxelDimension.Full)
                ) + offset;

                var voxelFace = new VoxelFace(
                    anchor,
                    (byte)face,
                    (byte)(VoxelDimension.Full - 1),
                    (byte)(VoxelDimension.Full - 1),
                    (ushort)blockRegistry.GetFaceTextureLayer(block, face),
                    light.Value
                );

                target.Add(voxelFace);
            }
        }

        return ([.. opaque], [.. transparent]);
    }
}