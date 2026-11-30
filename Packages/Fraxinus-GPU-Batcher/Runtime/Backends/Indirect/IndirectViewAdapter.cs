using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using FraxinusEngine.Rendering.Ultra;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Fraxinus.GPUBatcher.Backends.Indirect
{
    internal static class IndirectViewAdapter
    {
        internal static bool SupportsCamera(Camera camera) => SupportsCamera(camera, 0);

        // A zero mask queries the camera alone. With a mask, all requested layers
        // must be served by the same forward producer that will execute the draw.
        internal static bool SupportsCamera(Camera camera, int requiredLayerMask)
        {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            if (!IsSupportedView(camera) || !(GraphicsSettings.currentRenderPipeline is UltraRenderPipelineAsset asset))
                return false;
            // UltraRenderPipeline.GetRenderer uses the asset's default for Scene View and
            // falls back to it for cameras without a renderer override.
            ScriptableRenderer renderer = null;
            if (camera.cameraType != CameraType.SceneView && camera.TryGetComponent<UltraAdditionalCameraData>(out var data))
                renderer = data.scriptableRenderer;
            if (!TryGetOpaqueRoute(renderer ?? asset.scriptableRenderer, out _, out int layers)) return false;
            int mask = camera.cullingMask & layers;
            return mask != 0 && (mask & requiredLayerMask) == requiredLayerMask;
#else
            return false;
#endif
        }

#if UNITY_EDITOR
        // The terrain's native vegetation switch affects every view of the scene.
        // Accept the ordinary main Game camera and/or each open shaded main-stage Scene View.
        internal static bool SupportsEditorTerrainViews(int requiredLayerMask)
        {
            if (StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle()) return false;
            bool hasView = false;
            if (Camera.allCamerasCount != 0)
            {
                var main = Camera.main;
                if (Camera.allCamerasCount != 1 || !main || !SupportsCamera(main, requiredLayerMask)) return false;
                hasView = true;
            }
            var views = SceneView.sceneViews;
            for (int i = 0; i < views.Count; ++i)
            {
                if (!(views[i] is SceneView view) || !view.camera) continue;
                if (!SupportsCamera(view.camera, requiredLayerMask)) return false;
                hasView = true;
            }
            return hasView;
        }

        internal static bool IsMainStageSceneView(Camera camera)
        {
            if (!camera || camera.cameraType != CameraType.SceneView ||
                StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle()) return false;
            if (camera.scene.IsValid() && EditorSceneManager.IsPreviewScene(camera.scene)) return false;
            ulong sceneMask = camera.overrideSceneCullingMask;
            if (sceneMask != 0 && (sceneMask & SceneCullingMasks.MainStageSceneViewObjects) == 0) return false;
            var views = SceneView.sceneViews;
            for (int i = 0; i < views.Count; ++i)
            {
                if (!(views[i] is SceneView view) || view.camera != camera) continue;
                var mode = view.cameraMode.drawMode;
                return !view.isUsingSceneFiltering && (mode == DrawCameraMode.Textured || mode == DrawCameraMode.Normal);
            }
            return false;
        }
#endif

#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
        internal static bool IsSupportedView(Camera camera)
        {
            if (!camera || camera.stereoEnabled) return false;
            var target = camera.targetTexture;
            if (target && target.graphicsFormat == GraphicsFormat.None) return false;
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                // Unity explicitly renders the hidden Scene View camera. Its Camera.enabled
                // can be false while executing a valid render graph.
                if (camera.cameraType == CameraType.SceneView) return IsMainStageSceneView(camera);
                if (camera != Camera.main || !camera.gameObject.scene.isLoaded ||
                    EditorSceneManager.IsPreviewScene(camera.gameObject.scene) ||
                    StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle() ||
                    StageUtility.GetStageHandle(camera.gameObject) != StageUtility.GetMainStageHandle()) return false;
            }
#endif
            if (!camera.isActiveAndEnabled || camera.cameraType != CameraType.Game) return false;
            return !camera.TryGetComponent<UltraAdditionalCameraData>(out var data) ||
                (data.renderType == CameraRenderType.Base && (data.cameraStack == null || data.cameraStack.Count == 0));
        }

        // Match the native material route before taking ownership. The RP validates the
        // actual camera attachments and per-frame filters again when recording its pass.
        internal static bool TryGetOpaqueRoute(ScriptableRenderer renderer, out ScriptableRenderPassNode producer, out int layerMask)
        {
            producer = null;
            layerMask = 0;
            if (renderer == null) return false;
            GBufferPassNode gbuffer = null;
            DeferredObjectPass deferred = null;
            DrawObjectsPass forward = null;
            bool ambiguousGBuffer = false, ambiguousDeferred = false, ambiguousForward = false;
            int nesting = 0, opaqueLayers = 0;
            foreach (var node in renderer.sortedNodes)
            {
                if (node is ContextBeginNode) { ++nesting; continue; }
                if (node is ContextEndNode) { --nesting; continue; }
                if (!(node is ScriptableRenderPassNode pass) || !pass.active || pass.computeOrder < 0 || !pass.canProcess) continue;
                opaqueLayers |= pass.GetOpaqueLayerMask().value;
                if (nesting != 0) continue;
                if (pass is GBufferPassNode gb)
                {
                    ambiguousGBuffer |= gbuffer != null;
                    gbuffer = gb;
                }
                else if (pass is DeferredObjectPass lighting)
                {
                    ambiguousDeferred |= deferred != null;
                    deferred = lighting;
                }
                else if (pass is DrawObjectsPass draw && draw.supportsOpaqueRasterExtensions &&
                         draw.shaderTagIdStrings?.Contains("UltraForward") == true)
                {
                    ambiguousForward |= forward != null;
                    forward = draw;
                }
            }
            if (deferred != null)
            {
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLES3 ||
                    SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore) return false;
                if (ambiguousDeferred || ambiguousGBuffer || gbuffer == null ||
                    SourceOf(deferred, nameof(DeferredObjectPass.inGbuffer), "outGBuffer") != gbuffer ||
                    !UsesCameraTarget(gbuffer)) return false;
                producer = gbuffer;
                layerMask = opaqueLayers;
            }
            else
            {
                if (ambiguousForward || forward == null || !UsesCameraTarget(forward)) return false;
                producer = forward;
                layerMask = forward.layerMask.value;
            }
            return layerMask != 0;
        }

        private static ScriptableRenderPassNode SourceOf(ScriptableRenderPassNode node, string input, string output)
        {
            foreach (var port in node.inputPorts)
                if (port.fieldName == input)
                {
                    var edges = port.GetEdges();
                    if (edges.Count == 1 && edges[0].outputFieldName == output)
                        return edges[0].outputNode as ScriptableRenderPassNode;
                }
            return null;
        }

        private static bool UsesCameraTarget(ScriptableRenderPassNode node)
        {
            // Camera-target pass-through ports on the main graph originate at RenderDrivenPass.
            for (int count = 0; node != null && count < 128; ++count)
            {
                if (node is RenderDrivenPass) return true;
                node = SourceOf(node, "inCameraTarget", "outCameraTarget");
            }
            return false;
        }
#endif
    }
}
