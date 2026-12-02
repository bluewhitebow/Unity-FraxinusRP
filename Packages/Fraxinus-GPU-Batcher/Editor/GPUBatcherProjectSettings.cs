// Copyright (c) 2026 Milk_Drinker01. All rights reserved.

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace Fraxinus.GPUBatcher.Editor
{
    internal sealed class GPUBatcherProjectSettings : SettingsProvider
    {
        private const string k_path = "Project/Graphics/Fraxinus GPU Batcher";
        private const float k_maxWidth = 640f;
        private const float k_headerHeight = 32f;
        private const float k_rowHeight = 28f;

        private static readonly GUIContent s_backend = new("Backend", "Drawing backend requested by this project.");
        private static readonly GUIContent s_buffer = new("Instance data", "How Indirect vertex shaders read instance transforms.");
        private static readonly GUIContent s_baked = new("Baked occlusion", "Cull chunks using Unity's baked occlusion data.");
        private static readonly GUIContent s_hzb = new("GPU occlusion", "Select which depth buffer is used for hierarchical Z (HZB) culling.");
        private static readonly GUIContent[] s_occlusionModes =
        {
            new("Off"), new("Previous frame"), new("Depth prepass retest")
        };
        private static readonly GUIContent[] s_historyModes = { s_occlusionModes[0], s_occlusionModes[1] };
        private static readonly GUIContent s_editAsset = new("Edit configuration asset", "Select the active GPU Batcher configuration in the Inspector.");
        private static readonly GUIContent s_colorDraws = new("Color draws", "Submitted Indirect color commands for the most recent view, including commands with zero visible instances.");
        private static readonly GUIContent s_materialChanges = new("Material changes", "Consecutive submitted commands that use different materials.");
        private static readonly GUIContent s_meshChanges = new("Mesh changes", "Consecutive submitted commands that use different meshes.");

        private SerializedObject _settings;
        private SerializedProperty _backend, _buffer, _baked, _gpuOcclusion, _retest;
        private readonly Dictionary<string, SerializedProperty> _tuningProperties = new();
        private readonly HashSet<string> _customPoolFields = new();
        private bool _diagnosticsExpanded;
        private double _nextRepaint;

        private static class Styles
        {
            internal static readonly GUIStyle heading = new(EditorStyles.boldLabel) { fontSize = 13 };
            internal static readonly GUIStyle status = new(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight, clipping = TextClipping.Clip };
            internal static readonly GUIStyle foldout = new(EditorStyles.foldout) { fontStyle = FontStyle.Bold };
            internal static Color border => EditorGUIUtility.isProSkin ? new Color32(49,49,49,255) : new Color32(169,169,169,255);
            internal static Color surface => EditorGUIUtility.isProSkin ? new Color32(68,68,68,255) : new Color32(214,214,214,255);
            internal static Color active => EditorGUIUtility.isProSkin ? new Color32(115,195,167,255) : new Color32(34,112,86,255);
        }

        private sealed class TuningSection
        {
            internal readonly string title, sessionKey;
            internal readonly (string path, string label)[] fields;
            internal TuningSection(string title, params (string path, string label)[] fields)
            {
                this.title = title;
                this.fields = fields;
                sessionKey = k_path + "/Expanded/" + title;
            }

            internal bool Matches(string search)
            {
                if (string.IsNullOrWhiteSpace(search)) return false;
                if (title.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                foreach (var field in fields)
                    if (field.label.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        field.path.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            }
        }

        private static readonly TuningSection s_culling = new("Culling",
            (nameof(GPUBatcherConfig.hzbPixelExpansion), "HZB pixel expansion"),
            (nameof(GPUBatcherConfig.shadowCasterOcclusion), "Shadow caster occlusion"),
            (nameof(GPUBatcherConfig.defaultSmallMeshSize), "Small mesh size (%)"),
            (nameof(GPUBatcherConfig.defaultSmallMeshFadeMode), "Small mesh fade"),
            (nameof(GPUBatcherConfig.defaultSmallMeshFadeWidth), "Small mesh fade width"));

        private static readonly TuningSection s_pooling = new("Pooling & Memory",
            (nameof(GPUBatcherConfig.maxPoolRefsPerChunk), "Max pools per chunk"),
            (nameof(GPUBatcherConfig.initialChunkCount), "Initial chunk count"),
            (nameof(GPUBatcherConfig.initialPoolCapacity), "Initial pool capacity"),
            (nameof(GPUBatcherConfig.enableAutoCompaction), "Auto compaction"),
            (nameof(GPUBatcherConfig.prototypeIdleGracePeriod), "Prototype idle grace (s)"));

        // The runtime stores exact sizes (including values copied from an allocation
        // capture). The menu only translates an explicit selection into a value.
        private sealed class PoolPresets
        {
            internal readonly int[] values;
            internal readonly string[] labels;

            internal PoolPresets(params int[] values)
            {
                this.values = values;
                labels = new string[values.Length + 1];
                for (int i = 0; i < values.Length; i++)
                    labels[i] = values[i].ToString(CultureInfo.InvariantCulture);
                labels[values.Length] = "Custom";
            }
        }

        private static readonly Dictionary<string, PoolPresets> s_poolPresets = new()
        {
            [nameof(GPUBatcherConfig.maxPoolRefsPerChunk)] = new(16, 32, 64, 128, 256),
            [nameof(GPUBatcherConfig.initialChunkCount)] = new(64, 128, 256, 512, 1024, 2048),
            [nameof(GPUBatcherConfig.initialPoolCapacity)] = new(512, 1024, 2048, 4096, 8192, 16384),
            [nameof(GPUBatcherConfig.prototypeIdleGracePeriod)] = new(0, 5, 15, 30, 60, 120)
        };
        private static readonly string[] s_compactionOptions = { "Off", "On" };

        private static readonly TuningSection s_lod = new("LOD & Crossfade",
            (nameof(GPUBatcherConfig.maxShadowCrossfadeCascade), "Shadow crossfade cascades"),
            (nameof(GPUBatcherConfig.animatedCrossfadeMode), "Animated crossfade mode"),
            (nameof(GPUBatcherConfig.defaultAnimatedCrossfadeDuration), "Crossfade duration (s)"),
            (nameof(GPUBatcherConfig.skipIntermediateLODs), "Skip intermediate LODs"));

        private static readonly TuningSection s_terrain = new("Terrain",
            (nameof(GPUBatcherConfig.terrainMaxUploadsPerFrame), "Max uploads per frame"),
            (nameof(GPUBatcherConfig.terrainMaxUnloadsPerFrame), "Max unloads per frame"),
            (nameof(GPUBatcherConfig.terrainMaxConcurrentJobs), "Max concurrent jobs"),
            (nameof(GPUBatcherConfig.terrainCompleteJobsSameFrame), "Complete jobs this frame"),
            (nameof(GPUBatcherConfig.terrainSkipThrottleOnStart), "Skip throttle on start"),
            (nameof(GPUBatcherConfig.terrainDetailUnloadHysteresis), "Detail unload hysteresis (m)"),
            (nameof(GPUBatcherConfig.terrainDetailObjectMotionVectors), "Detail object motion vectors"),
            (nameof(GPUBatcherConfig.cullDetailsAtDetailDistance), "Cull at detail distance"),
#if FRAXINUS_RP
            (nameof(GPUBatcherConfig.allowTextureGrass), "Allow texture grass"),
#endif
            (nameof(GPUBatcherConfig.enableTerrainTreeSelection), "Scene tree selection"));

        private static readonly TuningSection[] s_tuning = { s_culling, s_pooling, s_lod, s_terrain };

        private GPUBatcherProjectSettings() : base(k_path, SettingsScope.Project)
        {
            var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GPU Batcher", "Rendering", "Backend", "BRG", "Indirect", "Instance data", "Auto", "SSBO", "Texture",
                "Visibility", "Baked occlusion", "GPU occlusion", "HZB", "Depth prepass retest", "Diagnostics", "Camera", "Draw calls",
                "Color draws", "Material changes", "Mesh changes", "Configuration asset" };
            foreach (var section in s_tuning)
            {
                terms.Add(section.title);
                foreach (var field in section.fields)
                {
                    terms.Add(field.label);
                    terms.Add(field.path);
                }
            }
            keywords = terms;
        }

        [SettingsProvider]
        private static SettingsProvider CreateProjectSettings() =>
            Rendering.BRGIndirectSubmission.hasNativeApi ? new GPUBatcherProjectSettings() : null;

        public override void OnGUI(string searchContext)
        {
            var config = GPUBatcherConfig.instance;
            if (!config) return;
            if (_settings == null || _settings.targetObject != config)
            {
                _settings?.Dispose();
                _settings = new SerializedObject(config);
                _backend = _settings.FindProperty(nameof(config.backend));
                _buffer = _settings.FindProperty(nameof(config.indirectBufferMode));
                _baked = _settings.FindProperty(nameof(config.useBakedOcclusionCulling));
                _gpuOcclusion = _settings.FindProperty("_useGPUOcclusionCulling");
                _retest = _settings.FindProperty(nameof(config.useHZBRetestPass));
                _tuningProperties.Clear();
                _customPoolFields.Clear();
                foreach (var section in s_tuning)
                    foreach (var field in section.fields)
                        _tuningProperties.Add(field.path, _settings.FindProperty(field.path));
            }

            _settings.UpdateIfRequiredOrScript();
            GPUBatcherConfigEditor.DrawPreloadWarnings(config);
            GUILayout.Space(6);
            var requested = (GPUBatcherBackendKind)_backend.intValue;
            bool indirect = requested == GPUBatcherBackendKind.Indirect;
            var live = GPUBatcherRenderer.activeBackend;
            Rect card = Card(indirect ? 2 : 1);
            GUI.Label(Heading(card), "Rendering", Styles.heading);
            string running = live == GPUBatcherBackendKind.Indirect ? $"Indirect / {GPUBatcherRenderer.activeIndirectBufferMode}" : live?.ToString();
            DrawStatus(Heading(card), running);
            EnumRow(Row(card, 0), s_backend, _backend);
            if (indirect) EnumRow(Row(card, 1), s_buffer, _buffer);

            DrawBackendWarnings(requested, (GPUBatcherBufferMode)_buffer.intValue);
            foreach (var section in s_tuning)
                DrawTuningSection(section, searchContext, indirect);
            _settings.ApplyModifiedProperties();

            GUILayout.Space(10);
            DrawDiagnostics(searchContext);
            GUILayout.Space(6);
            Rect link = ContentRect(22f);
            link.width = Mathf.Min(link.width, EditorStyles.linkLabel.CalcSize(s_editAsset).x + 4f);
            if (GUI.Button(link, s_editAsset, EditorStyles.linkLabel))
            {
                Selection.activeObject = config;
                EditorGUIUtility.PingObject(config);
            }
        }

        private void DrawTuningSection(TuningSection section, string search, bool indirect)
        {
            GUILayout.Space(6);
            bool searching = section.Matches(search);
            bool expanded = searching || SessionState.GetBool(section.sessionKey, false);
            bool culling = section == s_culling;
            int first = culling ? 2 : 0;
            Rect card = Card(first + (expanded ? section.fields.Length : 0));
            Rect header = Heading(card);
            header.xMin += 4f;
            bool next = EditorGUI.Foldout(header, expanded, section.title, true, Styles.foldout);
            if (!searching && next != expanded) SessionState.SetBool(section.sessionKey, next);

            if (culling) DrawOcclusionControls(card);
            if (!expanded) return;
            for (int i = 0; i < section.fields.Length; ++i)
            {
                var field = section.fields[i];
                DrawTuningField(Row(card, first + i), _tuningProperties[field.path], field.label, indirect);
            }
        }

        private void DrawOcclusionControls(Rect card)
        {
            Rect baked = Row(card, 0);
            EditorGUI.BeginProperty(baked, s_baked, _baked);
            EditorGUI.BeginChangeCheck();
            bool useBaked = EditorGUI.Toggle(WithLabel(baked, s_baked), _baked.boolValue);
            if (EditorGUI.EndChangeCheck()) _baked.boolValue = useBaked;
            EditorGUI.EndProperty();
            DrawOcclusion(Row(card, 1));
        }

        private void DrawTuningField(Rect row, SerializedProperty prop, string text, bool indirect)
        {
            string path = prop.name;
            bool brgOnly = path == nameof(GPUBatcherConfig.shadowCasterOcclusion) ||
                           path == nameof(GPUBatcherConfig.maxShadowCrossfadeCascade) ||
                           path == nameof(GPUBatcherConfig.terrainDetailObjectMotionVectors);
#if FRAXINUS_RP
            brgOnly |= path == nameof(GPUBatcherConfig.allowTextureGrass);
#endif
            bool disabled = (brgOnly && indirect) || path switch
            {
                nameof(GPUBatcherConfig.hzbPixelExpansion) => !_gpuOcclusion.boolValue || _retest.boolValue,
                nameof(GPUBatcherConfig.shadowCasterOcclusion) => !_gpuOcclusion.boolValue,
                nameof(GPUBatcherConfig.defaultSmallMeshFadeWidth) =>
                    _tuningProperties[nameof(GPUBatcherConfig.defaultSmallMeshFadeMode)].intValue != (int)MinScreenSizeFadeMode.Crossfade,
                _ => false
            };
            var label = new GUIContent(text, brgOnly && indirect ? "BRG only. " + prop.tooltip : prop.tooltip);
            float saved = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Min(220f, row.width * .55f);
            try
            {
                using (new EditorGUI.DisabledScope(disabled))
                {
                    // Draw integer fields explicitly: several carry Inspector-only Header decorators.
                    if (s_poolPresets.TryGetValue(path, out var presets))
                        DrawPoolPreset(row, prop, label, presets);
                    else if (path == nameof(GPUBatcherConfig.enableAutoCompaction))
                    {
                        EditorGUI.BeginProperty(row, label, prop);
                        int choice = EditorGUI.Popup(EditorGUI.PrefixLabel(row, label), prop.boolValue ? 1 : 0, s_compactionOptions);
                        if ((choice == 1) != prop.boolValue) prop.boolValue = choice == 1;
                        EditorGUI.EndProperty();
                    }
                    else if (path == nameof(GPUBatcherConfig.maxShadowCrossfadeCascade))
                        EditorGUI.IntSlider(row, prop, 0, 4, label);
                    else if (prop.propertyType == SerializedPropertyType.Integer)
                        EditorGUI.DelayedIntField(row, prop, label);
                    else
                        EditorGUI.PropertyField(row, prop, label);
                }
            }
            finally { EditorGUIUtility.labelWidth = saved; }
        }

        private void DrawPoolPreset(Rect row, SerializedProperty prop, GUIContent label, PoolPresets presets)
        {
            bool seconds = prop.propertyType == SerializedPropertyType.Float;
            double currentValue = seconds ? (double)prop.floatValue : prop.intValue;
            int custom = presets.values.Length;
            int selected = custom;
            if (!_customPoolFields.Contains(prop.propertyPath))
                for (int i = 0; i < custom; i++)
                    if (currentValue == presets.values[i]) { selected = i; break; }

            EditorGUI.BeginProperty(row, label, prop);
            Rect valueRect = EditorGUI.PrefixLabel(row, label);
            Rect menuRect = valueRect;
            if (selected == custom) menuRect.width = Mathf.Floor(valueRect.width * .5f);
            int choice = EditorGUI.Popup(menuRect, selected, presets.labels);
            if (choice != selected)
            {
                if (choice == custom)
                    _customPoolFields.Add(prop.propertyPath);
                else
                {
                    _customPoolFields.Remove(prop.propertyPath);
                    if (seconds) prop.floatValue = presets.values[choice];
                    else prop.intValue = presets.values[choice];
                }
            }
            else if (selected == custom)
            {
                valueRect.xMin = menuRect.xMax + 4f;
                EditorGUI.BeginChangeCheck();
                if (seconds)
                {
                    float value = EditorGUI.DelayedFloatField(valueRect, prop.floatValue);
                    if (EditorGUI.EndChangeCheck()) prop.floatValue = Mathf.Clamp(value, 0f, 120f);
                }
                else
                {
                    int value = EditorGUI.DelayedIntField(valueRect, prop.intValue);
                    if (EditorGUI.EndChangeCheck()) prop.intValue = Mathf.Max(1, value);
                }
            }
            EditorGUI.EndProperty();
        }

        private static Rect ContentRect(float height)
        {
            Rect r = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            r.x += 8f;
            r.width = Mathf.Clamp(r.width - 16f, 0f, k_maxWidth);
            return r;
        }

        private static Rect Card(int rows)
        {
            Rect r = ContentRect(k_headerHeight + rows * k_rowHeight + 6f);
            if (Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(r, Styles.border);
                EditorGUI.DrawRect(new Rect(r.x + 1, r.y + 1, r.width - 2, r.height - 2), Styles.surface);
            }
            return r;
        }

        private static Rect Heading(Rect card) => new(card.x + 12, card.y + 1, card.width - 24, k_headerHeight);

        private static Rect Row(Rect card, int index)
        {
            float line = EditorGUIUtility.singleLineHeight;
            return new Rect(card.x + 12, card.y + k_headerHeight + index * k_rowHeight + (k_rowHeight - line) * .5f, card.width - 24, line);
        }

        private static Rect WithLabel(Rect rect, GUIContent label)
        {
            float saved = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Min(165f, rect.width * .43f);
            try { return EditorGUI.PrefixLabel(rect, label); }
            finally { EditorGUIUtility.labelWidth = saved; }
        }

        private static void EnumRow(Rect row, GUIContent label, SerializedProperty prop)
        {
            EditorGUI.BeginProperty(row, label, prop);
            EditorGUI.BeginChangeCheck();
            int selected = EditorGUI.Popup(WithLabel(row, label), prop.enumValueIndex, prop.enumDisplayNames);
            if (EditorGUI.EndChangeCheck()) prop.enumValueIndex = selected;
            EditorGUI.EndProperty();
        }

        private static void DrawStatus(Rect header, string running)
        {
            var label = new GUIContent(running == null ? "Idle" : "Active   " + running,
                "Renderer and instance data path currently in use by the editor.");
            float width = Mathf.Min(Styles.status.CalcSize(label).x + 2, Mathf.Max(0, header.width - 70));
            var r = new Rect(header.xMax - width, header.y, width, header.height);
            GUI.Label(r, label, Styles.status);
            if (running != null && Event.current.type == EventType.Repaint)
                EditorGUI.DrawRect(new Rect(r.x - 9, Mathf.Round(r.center.y) - 2, 4, 4), Styles.active);
        }

        private void DrawOcclusion(Rect row)
        {
            int current = !_gpuOcclusion.boolValue ? 0 : _retest.boolValue ? 2 : 1;
            bool supportsRetest = GPUBatcherConfig.hzbRetestPassCompatible;
            var options = supportsRetest || current == 2 ? s_occlusionModes : s_historyModes;
            EditorGUI.BeginProperty(row, s_hzb, _gpuOcclusion);
            EditorGUI.BeginChangeCheck();
            int mode = EditorGUI.Popup(WithLabel(row, s_hzb), current, options);
            if (EditorGUI.EndChangeCheck())
            {
                _gpuOcclusion.boolValue = mode != 0;
                if (mode != 0) _retest.boolValue = mode == 2;
            }
            EditorGUI.EndProperty();
            if (_gpuOcclusion.boolValue && _retest.boolValue && !supportsRetest)
                Warning("Depth prepass retest requires the Fraxinus depth prepass injection.");
        }

        private static void DrawBackendWarnings(GPUBatcherBackendKind backend, GPUBatcherBufferMode mode)
        {
            if (backend == GPUBatcherBackendKind.Indirect && !GPUBatcherRenderer.SupportsIndirectBufferMode(mode))
                Warning("The selected instance data mode is unavailable on this graphics device.");
#if UNITY_6000_0_OR_NEWER || TUANJIE_1_6_OR_NEWER
#if UNITY_6000_0_OR_NEWER
            bool keepVariants = EditorGraphicsSettings.batchRendererGroupShaderStrippingMode == BatchRendererGroupStrippingMode.KeepAll;
#else
            bool keepVariants = EditorGraphicsSettings.batchRendererGroupStrippingMode == BrgStrippingMode.KeepAll;
#endif
            if (backend == GPUBatcherBackendKind.BRG && !keepVariants)
                Warning("Set BatchRendererGroup Variants to Keep All in Graphics > Shader Stripping before building.", MessageType.Error);
#endif
        }

        private static void Warning(string message, MessageType type = MessageType.Warning)
        {
            EditorGUILayout.HelpBox(message, type);
        }

        private static void ColorCommandRow(GUIContent label, string game, string scene, bool heading = false)
        {
            Rect row = ContentRect(21f);
            row.xMin += 12f;
            Rect values = WithLabel(row, label);
            float width = Mathf.Min(90f, values.width * .5f);
            var style = heading ? EditorStyles.miniBoldLabel : EditorStyles.label;
            GUI.Label(new Rect(values.x, values.y, width, values.height), game, style);
            GUI.Label(new Rect(values.x + width, values.y, width, values.height), scene, style);
        }

        private void DrawDiagnostics(string search)
        {
            Rect bar = ContentRect(k_headerHeight);
            EditorGUI.DrawRect(new Rect(bar.x, bar.y, bar.width, 1), Styles.border);
            bool searching = !string.IsNullOrWhiteSpace(search) &&
                ("Diagnostics Camera Draw calls Color draws Material changes Mesh changes Occlusion Registered instances".IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
            var system = GPUBatcherRenderer.initializedRenderer;
            bool open = EditorGUI.Foldout(new Rect(bar.x + 12, bar.y + 1, bar.width - 12, bar.height - 2),
                _diagnosticsExpanded || searching, "Diagnostics", true, Styles.foldout);
            if (!searching) _diagnosticsExpanded = open;
            if (!open) return;
            if (system == null)
            {
                DiagnosticRow("Renderer", "Idle");
                return;
            }
#if DEBUG
            DiagnosticRow("Registered instances", system.statInstances.ToString("N0"));
#endif
            if (GPUBatcherRenderer.activeBackend == GPUBatcherBackendKind.Indirect)
            {
                var game = system.lastGameColorSubmission;
                var scene = system.lastSceneColorSubmission;
                ColorCommandRow(new GUIContent("CPU submissions", "Changes compare adjacent color commands. The first command contributes zero changes. Driver state changes can be inspected in a frame capture."),
                    "Game", "Scene", true);
                ColorCommandRow(s_colorDraws, game.submittedCommands.ToString("N0"), scene.submittedCommands.ToString("N0"));
                ColorCommandRow(s_materialChanges, game.materialChanges.ToString("N0"), scene.materialChanges.ToString("N0"));
                ColorCommandRow(s_meshChanges, game.meshChanges.ToString("N0"), scene.meshChanges.ToString("N0"));
                DiagnosticRow("Camera occlusion", system.GetLastHZBCull(Camera.main));
            }
#if DEBUG
            if (system.computeRenderedTriangles)
            {
                foreach (var entry in system.perCameraMeshStatsMap)
                {
#if UNITY_6000_3_OR_NEWER
                    var camera = EditorUtility.EntityIdToObject(entry.Key);
#else
                    var camera = EditorUtility.InstanceIDToObject(entry.Key);
#endif
                    DiagnosticRow(camera ? camera.name : "Camera", $"{entry.Value.cameraInstances:N0} instances   /   {entry.Value.cameraTris:N0} tris");
                }
            }
#endif
            if (UnityEngine.FrameDebugger.enabled)
                EditorGUILayout.HelpBox("Capture a new frame in Frame Debugger after switching backends.", MessageType.Info);
        }

        private static void DiagnosticRow(string label, string value)
        {
            Rect row = ContentRect(23f);
            row.xMin += 12f;
            GUI.Label(WithLabel(row, new GUIContent(label)), value);
        }

        public override void OnInspectorUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < _nextRepaint) return;
            _nextRepaint = now + 0.5;
            Repaint();
        }

        public override void OnDeactivate()
        {
            _settings?.Dispose();
            _settings = null;
            _tuningProperties.Clear();
        }
    }
}
