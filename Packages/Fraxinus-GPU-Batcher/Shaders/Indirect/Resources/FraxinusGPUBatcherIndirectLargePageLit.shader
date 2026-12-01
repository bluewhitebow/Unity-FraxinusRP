Shader "Hidden/Fraxinus/GPU Batcher/Indirect Large Uniform Page Lit"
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

    HLSLINCLUDE
    #define FRAXINUS_INDIRECT_UNIFORM_PAGE 1
    #define FRAXINUS_INDIRECT_LARGE_PAGE 1
    ENDHLSL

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
            #include_with_pragmas "../IndirectDepthOnly.hlsl"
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
            #include_with_pragmas "../IndirectDepthNormals.hlsl"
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
