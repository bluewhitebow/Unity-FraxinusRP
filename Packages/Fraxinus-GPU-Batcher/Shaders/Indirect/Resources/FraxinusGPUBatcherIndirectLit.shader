Shader "Hidden/Fraxinus/GPU Batcher/Indirect Opaque Lit"
{
    Properties
    {
        [MainTexture] _BaseMap("Albedo", 2D) = "white" {}
        [MainColor] _BaseColor("Color", Color) = (1,1,1,1)
        _Metallic("Metallic", Range(0, 1)) = 0
        _Smoothness("Smoothness", Range(0, 1)) = 0.5
        [HideInInspector] _Surface("Surface", Float) = 0
        [HideInInspector] _Cull("Cull", Float) = 2
    }

    SubShader
    {
        Tags { "RenderPipeline"="UltraPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Cull [_Cull]
        ZWrite On
        ZTest LEqual

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UltraForwardOnly" }

            HLSLPROGRAM
            #include_with_pragmas "../IndirectLitForward.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ColorMask 0

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex IndirectDepthVertex
            #pragma fragment IndirectDepthFragment
            #pragma multi_compile_instancing
            #pragma instancing_options nolightmap nolightprobe
            #include "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/Core.hlsl"
            #include "../IndirectTransforms.hlsl"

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
            ENDHLSL
        }

        Pass
        {
            Name "ForwardPrimed"
            Tags { "LightMode"="FraxinusIndirectForwardPrimed" }
            ZTest Equal
            ZWrite Off
            HLSLPROGRAM
            #include_with_pragmas "../IndirectLitForward.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex IndirectDepthNormalsVertex
            #pragma fragment IndirectDepthNormalsFragment
            #pragma multi_compile_instancing
            #pragma instancing_options nolightmap nolightprobe
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include_with_pragmas "Packages/com.bluewhitebow.fraxinus-rp/ShaderLibrary/RenderingLayers.hlsl"
            #include "../IndirectLitInput.hlsl"
            #include "Packages/com.bluewhitebow.fraxinus-rp/Shaders/LitDepthNormalsPass.hlsl"

            Varyings IndirectDepthNormalsVertex(IndirectAttributes input, out nointerpolation float lodFade : TEXCOORD12)
            {
                uint slot = FraxinusIndirectSlot(input.instanceID, lodFade);
                Varyings output = (Varyings)0;
                output.positionCS = TransformWorldToHClip(FraxinusIndirectPositionWS(slot, input.positionOS));
                output.normalWS = FraxinusIndirectNormalWS(slot, input.normalOS);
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
            ENDHLSL
        }

        // Match DeferredLights.OverwriteStencil for the Lit renderer-list entry.
        Pass
        {
            Name "GBuffer"
            Tags { "LightMode"="UniversalGBuffer" }
            Stencil { Ref 32 ReadMask 0 WriteMask 96 Comp Always Pass Replace }
            HLSLPROGRAM
            #include_with_pragmas "../IndirectLitGBuffer.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "GBufferPrimed"
            Tags { "LightMode"="FraxinusIndirectGBufferPrimed" }
            ZTest Equal
            ZWrite Off
            Stencil { Ref 32 ReadMask 0 WriteMask 96 Comp Always Pass Replace }
            HLSLPROGRAM
            #include_with_pragmas "../IndirectLitGBuffer.hlsl"
            ENDHLSL
        }

    }
    Fallback Off
}
