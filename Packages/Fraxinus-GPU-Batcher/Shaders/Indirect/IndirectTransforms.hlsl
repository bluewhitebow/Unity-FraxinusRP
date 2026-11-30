#ifndef FRAXINUS_BATCHER_INDIRECT_TRANSFORMS_INCLUDED
#define FRAXINUS_BATCHER_INDIRECT_TRANSFORMS_INCLUDED

ByteAddressBuffer _FraxinusIndirectMatrices;
ByteAddressBuffer _FraxinusIndirectVisibility;
int _FraxinusIndirectMatrixCapacity;
int _FraxinusIndirectVisibleBase;
int _FraxinusIndirectCrossFade;

uint FraxinusIndirectSlot(uint instanceID, out float fade)
{
    // startInstance is zero. The upper byte is the culling kernel's signed LOD fade.
    uint packed = _FraxinusIndirectVisibility.Load(((uint)_FraxinusIndirectVisibleBase + instanceID) * 4u);
    fade = max(asint(packed) >> 24, -127) * (1.0 / 127.0);
    return packed & 0x00ffffffu;
}

TEXTURE2D(_DitheringTexture);
float _DitheringTextureInvSize;

void FraxinusIndirectClipLOD(float2 pixel, float fade)
{
    if (_FraxinusIndirectCrossFade == 0) return;
    // The native LODCrossFade pass samples this same RP-provided screen-space texture.
    float threshold = SAMPLE_TEXTURE2D(_DitheringTexture, sampler_PointRepeat, pixel * _DitheringTextureInvSize).a;
    // Include a threshold tie on the outgoing LOD only (e.g. the last noise texel at fade == 1).
    bool keep = fade < 0.0 ? threshold > -fade : threshold <= fade;
    clip(keep ? 1.0 : -1.0);
}

float3x4 FraxinusIndirectAffine(uint slot)
{
    // GPUBatcher_Upload.compute stores four float3 columns in three contiguous float4s.
    uint address = slot * 48u;
    float4 a = asfloat(_FraxinusIndirectMatrices.Load4(address));
    float4 b = asfloat(_FraxinusIndirectMatrices.Load4(address + 16u));
    float4 c = asfloat(_FraxinusIndirectMatrices.Load4(address + 32u));
    return float3x4(a.x, a.w, b.z, c.y,
                    a.y, b.x, b.w, c.z,
                    a.z, b.y, c.x, c.w);
}

float3 FraxinusIndirectPositionWS(uint slot, float3 positionOS)
{
    return mul(FraxinusIndirectAffine(slot), float4(positionOS, 1.0));
}

float3 FraxinusIndirectNormalWS(uint slot, float3 normalOS)
{
    float3x4 worldToObject = FraxinusIndirectAffine((uint)_FraxinusIndirectMatrixCapacity + slot);
    return normalize(mul(normalOS, (float3x3)worldToObject));
}

#endif
