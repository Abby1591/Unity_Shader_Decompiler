namespace UnityShaderDecompiler.Core.DXBC.Chunks;

// SFI0 (Shader Feature Info) contains one little-endian 64-bit feature
// bitmask, not shader statistics. Keep every bit, including unknown flags.
// Temp counts and thread-group dimensions come from SHDR/SHEX declarations.
public class Sfi0Chunk
{
    public const ulong ViewportAndRtArrayIndexFromAnyShader = 0x2000UL;
    public ulong FeatureFlags { get; private set; }

    public bool RequiresViewportAndRtArrayIndexFromAnyShader =>
        (FeatureFlags & ViewportAndRtArrayIndexFromAnyShader) != 0;

    public void Read(BinaryReader reader)
    {
        // DxbcFile passes a stream bounded to the chunk payload.
        long size = reader.BaseStream.Length - reader.BaseStream.Position;
        if (size != sizeof(ulong))
            throw new InvalidDataException($"SFI0 payload must be 8 bytes; got {size}.");

        FeatureFlags = reader.ReadUInt64();
    }
}
