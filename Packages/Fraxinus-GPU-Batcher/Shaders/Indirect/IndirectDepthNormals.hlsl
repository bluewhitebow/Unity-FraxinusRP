#pragma target 4.5
#pragma vertex IndirectDepthNormalsVertex
#pragma fragment IndirectDepthNormalsFragment
#pragma multi_compile_instancing
#pragma instancing_options nolightmap nolightprobe
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#include_with_pragmas "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/RenderingLayers.hlsl"
#include "IndirectLitInput.hlsl"
#include "Packages/com.bluewhitebow.fraxinus-rp/Shaders/LitDepthNormalsPass.hlsl"

Varyings IndirectDepthNormalsVertex(IndirectAttributes input, out nointerpolation float lodFade : TEXCOORD12)
{
    uint slot = FraxinusIndirectSlot(input.instanceID, lodFade);
    Varyings output = (Varyings)0;
    float3 world, normal;
    FraxinusIndirectPositionNormalWS(slot, input.positionOS, input.normalOS, world, normal);
    output.positionCS = TransformWorldToHClip(world);
    output.normalWS = normal;
    return output;
}

void IndirectDepthNormalsFragment(Varyings input, nointerpolation float lodFade : TEXCOORD12,
    out half4 normal : SV_Target0
#ifdef _WRITE_RENDERING_LAYERS
    , out float4 layers : SV_Target1
#endif
)
{
    FraxinusIndirectClipLOD(input.positionCS.xy, lodFade);
    DepthNormalsFragment(input, normal
    #ifdef _WRITE_RENDERING_LAYERS
        , layers
    #endif
    );
}
