#ifndef FRAXINUS_BATCHER_INDIRECT_LIT_INPUT_INCLUDED
#define FRAXINUS_BATCHER_INDIRECT_LIT_INPUT_INCLUDED

#include "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/Core.hlsl"
#include "IndirectTransforms.hlsl"

// Standalone indirect draws have no renderer's UnityPerDraw constants. These
// defaults match the batcher's ambient probe and the RP's default reflection map.
float4 _FraxinusIndirectAmbientSH[7];
uint _FraxinusIndirectRenderingLayer;
#undef unity_LightData
#define unity_LightData float4(0, 0, 1, 0)
#undef unity_ProbesOcclusion
#define unity_ProbesOcclusion half4(1, 1, 1, 1)
#define unity_SpecCube0 _GlossyEnvironmentCubeMap
#define samplerunity_SpecCube0 sampler_GlossyEnvironmentCubeMap
#define unity_SpecCube0_HDR _GlossyEnvironmentCubeMap_HDR
#define unity_SpecCube0_BoxMax float4(1, 1, 1, 1)
#define unity_SpecCube0_BoxMin float4(0, 0, 0, 0)
#define unity_SpecCube0_ProbePosition float4(0, 0, 0, 0)
#define unity_SpecCube1_BoxMax float4(1, 1, 1, 1)
#define unity_SpecCube1_BoxMin float4(0, 0, 0, 0)
#define unity_SpecCube1_ProbePosition float4(0, 0, 0, 0)
#define unity_SpecCube1_HDR float4(0, 0, 0, 0)
#define unity_SHAr _FraxinusIndirectAmbientSH[0]
#define unity_SHAg _FraxinusIndirectAmbientSH[1]
#define unity_SHAb _FraxinusIndirectAmbientSH[2]
#define unity_SHBr _FraxinusIndirectAmbientSH[3]
#define unity_SHBg _FraxinusIndirectAmbientSH[4]
#define unity_SHBb _FraxinusIndirectAmbientSH[5]
#define unity_SHC  _FraxinusIndirectAmbientSH[6]
#define GetMeshRenderingLayer() _FraxinusIndirectRenderingLayer

#include "Packages/com.bluewhitebow.fraxinus-rp/Shaders/LitInput.hlsl"

struct IndirectAttributes
{
    float3 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float2 uv : TEXCOORD0;
    uint instanceID : SV_InstanceID;
};

#endif
