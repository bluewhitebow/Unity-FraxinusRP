#ifndef FRAXINUS_BATCHER_INDIRECT_FORWARD_INCLUDED
#define FRAXINUS_BATCHER_INDIRECT_FORWARD_INCLUDED

#pragma target 4.5
#pragma vertex IndirectForwardVertex
#pragma fragment IndirectForwardFragment
#pragma multi_compile_instancing
#pragma instancing_options nolightmap nolightprobe
#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
#pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
#pragma multi_compile_fog
#include_with_pragmas "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/RenderingLayers.hlsl"

#include "IndirectLitInput.hlsl"
#include "Packages/com.bluewhitebow.fraxinus-rp/Shaders/LitForwardPass.hlsl"

Varyings IndirectForwardVertex(IndirectAttributes input, out nointerpolation float lodFade : TEXCOORD12)
{
    uint slot = FraxinusIndirectSlot(input.instanceID, lodFade);
    float3 world, normal;
    FraxinusIndirectPositionNormalWS(slot, input.positionOS, input.normalOS, world, normal);
    Varyings output = (Varyings)0;
    output.positionCS = TransformWorldToHClip(world);
    output.positionWS = world;
    output.normalWS = normal;
    output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
    OUTPUT_SH4(world, output.normalWS, GetWorldSpaceNormalizeViewDir(world), output.vertexSH, output.probeOcclusion);
#if !defined(_FOG_FRAGMENT)
    output.fogFactor = ComputeFogFactor(output.positionCS.z);
#endif
#if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
    VertexPositionInputs position = (VertexPositionInputs)0;
    position.positionWS = world;
    position.positionCS = output.positionCS;
    output.shadowCoord = GetShadowCoord(position);
#endif
    return output;
}

void IndirectForwardFragment(Varyings input, nointerpolation float lodFade : TEXCOORD12,
    out half4 color : SV_Target0
#ifdef _WRITE_RENDERING_LAYERS
    , out float4 layers : SV_Target1
#endif
#if defined(UNITY_VIRTUAL_TEXTURING)
    , out float4 feedback : ULTRA_VT_FEEDBACK_TARGET
#endif
)
{
    FraxinusIndirectClipLOD(input.positionCS.xy, lodFade);
    LitPassFragment(input, color
    #ifdef _WRITE_RENDERING_LAYERS
        , layers
    #endif
    #if defined(UNITY_VIRTUAL_TEXTURING)
        , feedback
    #endif
    );
}

#endif
