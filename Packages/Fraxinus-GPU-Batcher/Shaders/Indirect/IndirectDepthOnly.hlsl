#pragma target 4.5
#pragma vertex IndirectDepthVertex
#pragma fragment IndirectDepthFragment
#pragma multi_compile_instancing
#pragma instancing_options nolightmap nolightprobe
#include "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/Core.hlsl"
#include "IndirectTransforms.hlsl"

float4 IndirectDepthVertex(float3 positionOS : POSITION, uint instanceID : SV_InstanceID,
    out nointerpolation float lodFade : TEXCOORD0) : SV_POSITION
{
    uint slot = FraxinusIndirectSlot(instanceID, lodFade);
    return TransformWorldToHClip(FraxinusIndirectPositionWS(slot, positionOS));
}

half4 IndirectDepthFragment(float4 positionCS : SV_POSITION, nointerpolation float lodFade : TEXCOORD0) : SV_Target
{
    FraxinusIndirectClipLOD(positionCS.xy, lodFade);
    return 0;
}
