#ifndef FRAXINUS_BATCHER_INDIRECT_TRANSFORMS_INCLUDED
#define FRAXINUS_BATCHER_INDIRECT_TRANSFORMS_INCLUDED

#ifdef FRAXINUS_INDIRECT_UNIFORM_PAGE
#include "IndirectPageLayout.hlsl"
CBUFFER_START(_FraxinusIndirectPage)
    float4 _FraxinusPageVectors[FRAXINUS_PAGE_INSTANCES * FRAXINUS_PAGE_VECTORS_PER_INSTANCE];
    uint4 _FraxinusPageFades[FRAXINUS_PAGE_INSTANCES / 16];
CBUFFER_END
#elif defined(FRAXINUS_INDIRECT_VERTEX_TEXTURES)
Texture2D<float4> _FraxinusIndirectMatrixAtlas;
Texture2D<uint> _FraxinusIndirectVisibilityAtlas;
uint _FraxinusIndirectMatrixWidthShift;
uint _FraxinusIndirectVisibilityWidthShift;
uint _FraxinusIndirectVisibleBase;

uint2 FraxinusIndirectTexel(uint index, uint shift)
{
    return uint2(index & ((1u << shift) - 1u), index >> shift);
}
#else
ByteAddressBuffer _FraxinusIndirectMatrices;
ByteAddressBuffer _FraxinusIndirectVisibility;
int _FraxinusIndirectVisibleBase;
#endif
int _FraxinusIndirectCrossFade;

uint FraxinusIndirectSlot(uint instanceID, out float fade)
{
#ifdef FRAXINUS_INDIRECT_UNIFORM_PAGE
    uint packed = _FraxinusPageFades[instanceID >> 4u][(instanceID >> 2u) & 3u];
    uint shiftToHighByte = (3u - (instanceID & 3u)) * 8u;
    fade = max(asint(packed << shiftToHighByte) >> 24, -127) * (1.0 / 127.0);
    return instanceID;
#else
    // startInstance is zero. The upper byte is the culling kernel's signed LOD fade.
#ifdef FRAXINUS_INDIRECT_VERTEX_TEXTURES
    uint2 texel = FraxinusIndirectTexel(_FraxinusIndirectVisibleBase + instanceID, _FraxinusIndirectVisibilityWidthShift);
    uint packed = _FraxinusIndirectVisibilityAtlas.Load(int3(texel, 0));
#else
    uint packed = _FraxinusIndirectVisibility.Load(((uint)_FraxinusIndirectVisibleBase + instanceID) * 4u);
#endif
    fade = max(asint(packed) >> 24, -127) * (1.0 / 127.0);
    return packed & 0x00ffffffu;
#endif
}

TEXTURE2D(_DitheringTexture);
float _DitheringTextureInvSize;

void FraxinusIndirectClipLOD(float2 pixel, float fade)
{
    if (_FraxinusIndirectCrossFade == 0) return;
    if (fade >= 1.0) return; // Fully opaque entry in a shared LOD bucket.
    // The native LODCrossFade pass samples this same RP-provided screen-space texture.
    float threshold = SAMPLE_TEXTURE2D(_DitheringTexture, sampler_PointRepeat, pixel * _DitheringTextureInvSize).a;
    // Include a threshold tie on the outgoing LOD only (e.g. the last noise texel at fade == 1).
    bool keep = fade < 0.0 ? threshold > -fade : threshold <= fade;
    clip(keep ? 1.0 : -1.0);
}

void FraxinusLoadAffine(uint slot, out float4 a, out float4 b, out float4 c)
{
    // GPUBatcher_Upload.compute stores four float3 columns in three contiguous float4s.
#ifdef FRAXINUS_INDIRECT_UNIFORM_PAGE
    uint baseVector = slot * FRAXINUS_PAGE_VECTORS_PER_INSTANCE;
    a = _FraxinusPageVectors[baseVector];
    b = _FraxinusPageVectors[baseVector + 1u];
    c = _FraxinusPageVectors[baseVector + 2u];
#elif defined(FRAXINUS_INDIRECT_VERTEX_TEXTURES)
    uint texel = slot * 3u;
    a = _FraxinusIndirectMatrixAtlas.Load(int3(FraxinusIndirectTexel(texel, _FraxinusIndirectMatrixWidthShift), 0));
    b = _FraxinusIndirectMatrixAtlas.Load(int3(FraxinusIndirectTexel(texel + 1u, _FraxinusIndirectMatrixWidthShift), 0));
    c = _FraxinusIndirectMatrixAtlas.Load(int3(FraxinusIndirectTexel(texel + 2u, _FraxinusIndirectMatrixWidthShift), 0));
#else
    uint address = slot * 48u;
    a = asfloat(_FraxinusIndirectMatrices.Load4(address));
    b = asfloat(_FraxinusIndirectMatrices.Load4(address + 16u));
    c = asfloat(_FraxinusIndirectMatrices.Load4(address + 32u));
#endif
}

float3x4 FraxinusUnpackAffine(float4 a, float4 b, float4 c)
{
    return float3x4(a.x, a.w, b.z, c.y,
                    a.y, b.x, b.w, c.z,
                    a.z, b.y, c.x, c.w);
}

float3 FraxinusIndirectPositionWS(uint slot, float3 positionOS)
{
    float4 a, b, c;
    FraxinusLoadAffine(slot, a, b, c);
    return mul(FraxinusUnpackAffine(a, b, c), float4(positionOS, 1.0));
}

void FraxinusIndirectPositionNormalWS(uint slot, float3 positionOS, float3 normalOS,
    out float3 positionWS, out float3 normalWS)
{
    float4 a, b, c;
    FraxinusLoadAffine(slot, a, b, c);
    positionWS = mul(FraxinusUnpackAffine(a, b, c), float4(positionOS, 1.0));
    // Reuse the three O2W vectors loaded for position; match ComputeMatrixForInstance exactly.
    float3 x = a.xyz;
    float3 y = float3(a.w, b.xy);
    float3 z = float3(b.zw, c.x);
    x *= rcp(max(dot(x, x), 1e-20));
    y *= rcp(max(dot(y, y), 1e-20));
    z *= rcp(max(dot(z, z), 1e-20));
    normalWS = normalize(x * normalOS.x + y * normalOS.y + z * normalOS.z);
}

#endif
