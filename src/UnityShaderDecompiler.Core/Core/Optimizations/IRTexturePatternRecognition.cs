using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Core.Optimizations;

// Keep the public recognition hook for compatibility. The IR already
// models the sampling mode faithfully. SampleLevel(..., 0) is NOT Sample:
// the former selects an explicit mip level, the latter uses derivatives.
// Dropping the LOD also makes valid divergent-loop samples derivative-dependent.
public static class IRTexturePatternRecognition
{
    public static bool Run(List<IRBlock> blocks) => false;
}
