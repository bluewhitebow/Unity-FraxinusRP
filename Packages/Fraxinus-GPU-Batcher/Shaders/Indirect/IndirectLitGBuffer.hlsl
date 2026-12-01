#ifndef FRAXINUS_BATCHER_INDIRECT_GBUFFER_INCLUDED
#define FRAXINUS_BATCHER_INDIRECT_GBUFFER_INCLUDED

#pragma target 4.5
#pragma exclude_renderers gles3 glcore
#pragma vertex IndirectGBufferVertex
#pragma fragment IndirectGBufferFragment
#pragma multi_compile_instancing
#pragma instancing_options nolightmap nolightprobe
#pragma multi_compile _ _FORWARD_PLUS
#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
#pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
#pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
#pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
#pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
#pragma multi_compile _ LIGHTMAP_SHADOW_MIXING
#pragma multi_compile _ SHADOWS_SHADOWMASK
#include_with_pragmas "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/RenderingLayers.hlsl"
#include_with_pragmas "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/ProbeVolumeVariants.hlsl"

#include "IndirectLitInput.hlsl"
#include "Packages/com.bluewhitebow.fraxinus-rp/Shaders/LitGBufferPass.hlsl"

Varyings IndirectGBufferVertex(IndirectAttributes input, out nointerpolation float lodFade : TEXCOORD12)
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
#if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
    VertexPositionInputs position = (VertexPositionInputs)0;
    position.positionWS = world;
    position.positionCS = output.positionCS;
    output.shadowCoord = GetShadowCoord(position);
#endif
    return output;
}

FragmentOutput IndirectGBufferFragment(Varyings input, nointerpolation float lodFade : TEXCOORD12)
{
    FraxinusIndirectClipLOD(input.positionCS.xy, lodFade);
    return LitGBufferPassFragment(input);
}

#endif
