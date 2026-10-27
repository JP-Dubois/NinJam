using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace IndusTrial.SceneSync
{
    /// <summary>
    /// An Inspector for the dashboard: what Unity's default Inspector draws for a GameObject — its
    /// header, every component's visible serialized properties, and the materials of its renderers —
    /// plus the edits to write each of those back, with Undo.
    ///
    ///   scene_sync_inspect               the whole Inspector for one GameObject
    ///   scene_sync_set_property          one SerializedProperty on a component, by path
    ///   scene_sync_set_gameobject        name / active / tag / layer / static
    ///   scene_sync_set_material_property one shader property on a material asset
    /// </summary>
    static class SceneSyncInspector
    {
        /// <summary>Array elements beyond this are summarized, not listed.</summary>
        const int MaxArrayElements = 64;
        const int MaxDepth = 8;

        [CliCommand("scene_sync_inspect", "Inspector contents for one GameObject: header, components with their visible serialized properties, and renderer materials.",
            Tags = new[] { "gameobjects", "gameobjects/components" })]
        static object Inspect([CliArg("id", "GameObject id from scene_sync_snapshot")] string id)
        {
            var go = SceneSyncCommands.Resolve(id) as GameObject ?? throw new ArgumentException($"No GameObject with id {id}");

            var components = new List<object>();
            foreach (var component in go.GetComponents<Component>())
            {
                if (component == null)
                {
                    components.Add(new { id = (string)null, type = "Missing", title = "Missing (Script)", enabled = (bool?)null, properties = Array.Empty<object>() });
                    continue;
                }
                if (component is Transform) continue;  // the header covers it, as in the Editor
                components.Add(new
                {
                    id = SceneSyncCommands.Id(component),
                    type = component.GetType().Name,
                    title = ObjectNames.GetInspectorTitle(component),
                    enabled = EnabledState(component),
                    properties = ReadProperties(new SerializedObject(component)),
                });
            }

            var t = go.transform;
            return new
            {
                id,
                name = go.name,
                active = go.activeSelf,
                tag = go.tag,
                layer = go.layer,
                isStatic = go.isStatic,
                prefab = PrefabUtility.IsPartOfPrefabInstance(go) ? AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(go)) : null,
                tags = InternalEditorUtility.tags,
                layers = Enumerable.Range(0, 32).Select(i => new { index = i, name = LayerMask.LayerToName(i) }).Where(l => l.name.Length > 0).ToArray(),
                transform = new
                {
                    id = SceneSyncCommands.Id(t),
                    position = V(t.localPosition),
                    rotation = V(TransformUtils.GetInspectorRotation(t)),
                    scale = V(t.localScale),
                },
                components,
                materials = Materials(go),
            };
        }

        [CliCommand("scene_sync_set_property", "Set one serialized property on a component (one Undo step). Value shapes match scene_sync_inspect.",
            Tags = new[] { "gameobjects/components" })]
        static object SetProperty(
            [CliArg("component", "Component id from scene_sync_inspect")] string componentId,
            [CliArg("path", "SerializedProperty path")] string path,
            [CliArg("value", "New value")] JToken value)
        {
            var component = SceneSyncCommands.Resolve(componentId) as Component ?? throw new ArgumentException($"No component with id {componentId}");
            var so = new SerializedObject(component);
            var property = so.FindProperty(path) ?? throw new ArgumentException($"{component.GetType().Name} has no property '{path}'");
            Write(property, value);
            so.ApplyModifiedProperties();  // records Undo and marks the scene dirty
            return new { component = componentId, path, value = Read(property, 0) };
        }

        [CliCommand("scene_sync_set_gameobject", "Set a GameObject's name, active state, tag, layer or static flag (one Undo step).",
            Tags = new[] { "gameobjects" })]
        static object SetGameObject(
            [CliArg("id", "GameObject id")] string id,
            [CliArg("name", "New name")] string name = null,
            [CliArg("active", "Active state")] bool? active = null,
            [CliArg("tag", "Tag")] string tag = null,
            [CliArg("layer", "Layer index")] int? layer = null,
            [CliArg("isStatic", "Static flag")] bool? isStatic = null)
        {
            var go = SceneSyncCommands.Resolve(id) as GameObject ?? throw new ArgumentException($"No GameObject with id {id}");
            Undo.RecordObject(go, $"Edit {go.name} from dashboard");
            if (name != null) go.name = name;
            if (active.HasValue) go.SetActive(active.Value);
            if (tag != null) go.tag = tag;
            if (layer.HasValue) go.layer = layer.Value;
            if (isStatic.HasValue) go.isStatic = isStatic.Value;
            return new { id };
        }

        [CliCommand("scene_sync_set_material_property", "Set a shader property on a material asset (one Undo step). Colors/vectors are arrays; floats are numbers.",
            Tags = new[] { "materials" })]
        static object SetMaterialProperty(
            [CliArg("material", "Material id from scene_sync_inspect")] string materialId,
            [CliArg("name", "Shader property name, e.g. _BaseColor")] string name,
            [CliArg("value", "New value")] JToken value)
        {
            var material = SceneSyncCommands.Resolve(materialId) as Material ?? throw new ArgumentException($"No material with id {materialId}");
            var shader = material.shader;
            var index = shader.FindPropertyIndex(name);
            if (index < 0) throw new ArgumentException($"{shader.name} has no property '{name}'");

            Undo.RecordObject(material, $"Edit {material.name} from dashboard");
            switch (shader.GetPropertyType(index))
            {
                case ShaderPropertyType.Color: material.SetColor(name, ToColor(value)); break;
                case ShaderPropertyType.Vector: material.SetVector(name, ToVector4(value)); break;
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range: material.SetFloat(name, value.Value<float>()); break;
                case ShaderPropertyType.Int: material.SetInteger(name, value.Value<int>()); break;
                default: throw new ArgumentException($"'{name}' is a {shader.GetPropertyType(index)} property; only colors, vectors and numbers can be set here.");
            }
            EditorUtility.SetDirty(material);
            return new { material = materialId, name };
        }

        // ── Reading ─────────────────────────────────────────────────────────────

        static bool? EnabledState(Component component) => component switch
        {
            Behaviour b => b.enabled,
            Renderer r => r.enabled,
            Collider c => c.enabled,
            _ => null,
        };

        /// <summary>The top-level visible properties, as the default Inspector iterates them.</summary>
        static List<object> ReadProperties(SerializedObject so)
        {
            var list = new List<object>();
            var it = so.GetIterator();
            var enterChildren = true;
            while (it.NextVisible(enterChildren))
            {
                enterChildren = false;
                if (it.propertyPath == "m_Script") continue;
                list.Add(Read(it, 0));
            }
            return list;
        }

        static object Read(SerializedProperty p, int depth)
        {
            object value = null;
            string[] options = null;
            List<object> children = null;
            int? arraySize = null;
            var type = p.propertyType.ToString();

            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.RenderingLayerMask:
                case SerializedPropertyType.Character:
                    value = p.longValue; break;
                case SerializedPropertyType.Boolean: value = p.boolValue; break;
                case SerializedPropertyType.Float: value = p.doubleValue; break;
                case SerializedPropertyType.String: value = p.stringValue; break;
                case SerializedPropertyType.Color: value = C(p.colorValue); break;
                case SerializedPropertyType.Vector2: value = new[] { p.vector2Value.x, p.vector2Value.y }; break;
                case SerializedPropertyType.Vector3: value = V(p.vector3Value); break;
                case SerializedPropertyType.Vector4: value = V4(p.vector4Value); break;
                case SerializedPropertyType.Quaternion: value = V(p.quaternionValue.eulerAngles); type = "Euler"; break;
                case SerializedPropertyType.Vector2Int: value = new[] { p.vector2IntValue.x, p.vector2IntValue.y }; break;
                case SerializedPropertyType.Vector3Int: value = new[] { p.vector3IntValue.x, p.vector3IntValue.y, p.vector3IntValue.z }; break;
                case SerializedPropertyType.Rect: value = new[] { p.rectValue.x, p.rectValue.y, p.rectValue.width, p.rectValue.height }; break;
                case SerializedPropertyType.Bounds: value = new { center = V(p.boundsValue.center), extents = V(p.boundsValue.extents) }; break;
                case SerializedPropertyType.Enum:
                    value = p.enumValueIndex;
                    options = p.enumDisplayNames;
                    break;
                case SerializedPropertyType.ObjectReference:
                    value = Reference(p.objectReferenceValue);
                    break;
                case SerializedPropertyType.Generic:
                case SerializedPropertyType.ManagedReference:
                    if (depth < MaxDepth) children = Children(p, depth);
                    break;
            }

            if (p.isArray && p.propertyType == SerializedPropertyType.Generic)
            {
                type = "Array";
                arraySize = p.arraySize;
                children = new List<object>();
                for (var i = 0; i < Math.Min(p.arraySize, MaxArrayElements) && depth < MaxDepth; i++)
                    children.Add(Read(p.GetArrayElementAtIndex(i), depth + 1));
            }

            return new
            {
                path = p.propertyPath,
                label = p.displayName,
                tooltip = string.IsNullOrEmpty(p.tooltip) ? null : p.tooltip,
                type,
                value,
                options,
                arraySize,
                editable = p.editable && Editable(p.propertyType),
                children,
            };
        }

        static List<object> Children(SerializedProperty p, int depth)
        {
            var list = new List<object>();
            var child = p.Copy();
            var end = p.GetEndProperty();
            if (!child.NextVisible(true)) return list;
            while (!SerializedProperty.EqualContents(child, end))
            {
                list.Add(Read(child, depth + 1));
                if (!child.NextVisible(false)) break;
            }
            return list;
        }

        static bool Editable(SerializedPropertyType type) => type switch
        {
            SerializedPropertyType.Integer or SerializedPropertyType.Boolean or SerializedPropertyType.Float
                or SerializedPropertyType.String or SerializedPropertyType.Color or SerializedPropertyType.Enum
                or SerializedPropertyType.Vector2 or SerializedPropertyType.Vector3 or SerializedPropertyType.Vector4
                or SerializedPropertyType.Quaternion or SerializedPropertyType.Vector2Int or SerializedPropertyType.Vector3Int
                or SerializedPropertyType.LayerMask or SerializedPropertyType.ArraySize => true,
            _ => false,
        };

        static object Reference(Object obj)
        {
            if (obj == null) return null;
            var assetPath = AssetDatabase.GetAssetPath(obj);
            return new
            {
                id = SceneSyncCommands.Id(obj),
                name = obj.name,
                type = obj.GetType().Name,
                assetPath = string.IsNullOrEmpty(assetPath) ? null : assetPath,
            };
        }

        static List<object> Materials(GameObject go)
        {
            var list = new List<object>();
            if (!go.TryGetComponent(out Renderer renderer)) return list;
            foreach (var material in renderer.sharedMaterials.Where(m => m != null).Distinct())
            {
                var shader = material.shader;
                var properties = new List<object>();
                for (var i = 0; i < shader.GetPropertyCount(); i++)
                {
                    if ((shader.GetPropertyFlags(i) & (ShaderPropertyFlags.HideInInspector | ShaderPropertyFlags.PerRendererData)) != 0) continue;
                    var name = shader.GetPropertyName(i);
                    var kind = shader.GetPropertyType(i);
                    object value = kind switch
                    {
                        ShaderPropertyType.Color => C(material.GetColor(name)),
                        ShaderPropertyType.Vector => V4(material.GetVector(name)),
                        ShaderPropertyType.Float or ShaderPropertyType.Range => material.GetFloat(name),
                        ShaderPropertyType.Int => material.GetInteger(name),
                        ShaderPropertyType.Texture => Reference(material.GetTexture(name)),
                        _ => null,
                    };
                    var range = kind == ShaderPropertyType.Range ? shader.GetPropertyRangeLimits(i) : (Vector2?)null;
                    properties.Add(new
                    {
                        name,
                        label = shader.GetPropertyDescription(i),
                        type = kind.ToString(),
                        value,
                        min = range?.x,
                        max = range?.y,
                        hdr = (shader.GetPropertyFlags(i) & ShaderPropertyFlags.HDR) != 0,
                    });
                }

                list.Add(new
                {
                    id = SceneSyncCommands.Id(material),
                    name = material.name,
                    shader = shader.name,
                    assetPath = AssetDatabase.GetAssetPath(material),
                    editable = !AssetDatabase.IsSubAsset(material) && AssetDatabase.IsOpenForEdit(material),
                    properties,
                });
            }
            return list;
        }

        // ── Writing ─────────────────────────────────────────────────────────────

        static void Write(SerializedProperty p, JToken v)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.LayerMask:
                    p.longValue = v.Value<long>(); break;
                case SerializedPropertyType.ArraySize: p.intValue = Math.Max(0, v.Value<int>()); break;
                case SerializedPropertyType.Boolean: p.boolValue = v.Value<bool>(); break;
                case SerializedPropertyType.Float: p.doubleValue = v.Value<double>(); break;
                case SerializedPropertyType.String: p.stringValue = v.Value<string>(); break;
                case SerializedPropertyType.Color: p.colorValue = ToColor(v); break;
                case SerializedPropertyType.Enum: p.enumValueIndex = v.Value<int>(); break;
                case SerializedPropertyType.Vector2: p.vector2Value = ToVector4(v); break;
                case SerializedPropertyType.Vector3: p.vector3Value = ToVector4(v); break;
                case SerializedPropertyType.Vector4: p.vector4Value = ToVector4(v); break;
                case SerializedPropertyType.Quaternion: p.quaternionValue = Quaternion.Euler(ToVector4(v)); break;
                case SerializedPropertyType.Vector2Int: p.vector2IntValue = new Vector2Int(v[0].Value<int>(), v[1].Value<int>()); break;
                case SerializedPropertyType.Vector3Int: p.vector3IntValue = new Vector3Int(v[0].Value<int>(), v[1].Value<int>(), v[2].Value<int>()); break;
                default: throw new ArgumentException($"'{p.propertyPath}' ({p.propertyType}) can't be edited from the dashboard yet.");
            }
        }

        static Color ToColor(JToken v) => new(v[0].Value<float>(), v[1].Value<float>(), v[2].Value<float>(), v.Count() > 3 ? v[3].Value<float>() : 1f);

        static Vector4 ToVector4(JToken v)
        {
            var a = v.Select(x => x.Value<float>()).ToArray();
            return new Vector4(a.ElementAtOrDefault(0), a.ElementAtOrDefault(1), a.ElementAtOrDefault(2), a.ElementAtOrDefault(3));
        }

        static float[] V(Vector3 v) => new[] { v.x, v.y, v.z };
        static float[] V4(Vector4 v) => new[] { v.x, v.y, v.z, v.w };
        static float[] C(Color c) => new[] { c.r, c.g, c.b, c.a };
    }
}
