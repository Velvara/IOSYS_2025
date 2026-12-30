using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Game.HexWorld.Editor
{
    /// <summary>
    /// Inspector for <see cref="HexWorldLayout"/>: size and Calculate, zone setup, zone rotation, a
    /// top-down diagram of the current plugs, and the combination list.
    /// </summary>
    [CustomEditor(typeof(HexWorldLayout))]
    public class HexWorldLayoutEditor : UnityEditor.Editor
    {
        private const float RowHeight = 22f;
        private const int MaxVisibleRows = 14;

        private static readonly string[] SideLabels = { "N", "NE", "SE", "S", "SW", "NW" };
        private static readonly string[] StateIcons = { "o", "→", "←" };
        private static readonly string[] StateNames = { "0°", "+120°", "240° (-120°)" };
        private static readonly int[] StateButtonOrder = { 2, 0, 1 }; // left arrow, o, right arrow

        private SerializedProperty _zoneSize;
        private SerializedProperty _zones;
        private SerializedProperty _combinations;
        private Vector2 _scroll;
        private Action _pending; // runs after the GUI is drawn and property edits are applied

        private HexWorldLayout World => (HexWorldLayout)target;

        private void OnEnable()
        {
            _zoneSize = serializedObject.FindProperty("zoneSize");
            _zones = serializedObject.FindProperty("zones");
            _combinations = serializedObject.FindProperty("combinations");
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            DrawSize();
            DrawZoneSetup();
            DrawZoneRotation();
            DrawDiagram();
            DrawCombinations();

            serializedObject.ApplyModifiedProperties();

            if (_pending == null) return;
            Action action = _pending;
            _pending = null;
            action();
            GUIUtility.ExitGUI();
        }

        // ---------------------------------------------------------------- Sections

        private void DrawSize()
        {
            EditorGUILayout.LabelField("Base Hexagon", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(_zoneSize, new GUIContent("Zone Size (m)", _zoneSize.tooltip));
            EditorGUILayout.LabelField(" ",
                $"Base radius {World.BaseRadius:0.###} m, container scale x{World.ContainerScale:0.###}",
                EditorStyles.miniLabel);

            if (World.NeedsCalculate)
                EditorGUILayout.HelpBox("The setup changed. Press Calculate to update the layout and the combination list.", MessageType.Info);
            if (GUILayout.Button("Calculate", GUILayout.Height(28f)))
                _pending = () => Modify("Calculate Hex World", w => w.Calculate());
        }

        private void DrawZoneSetup()
        {
            Header("Zones");
            for (int i = 0; i < _zones.arraySize; i++)
            {
                SerializedProperty zone = _zones.GetArrayElementAtIndex(i);
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        ZoneLabel(i, $"{i}  {World.Zones[i].name} zone ({ObjectNames.NicifyVariableName(((HexVertex)i).ToString())})");
                        SerializedProperty isFixed = zone.FindPropertyRelative("isFixed");
                        isFixed.boolValue = EditorGUILayout.ToggleLeft(
                            new GUIContent("isFixed", isFixed.tooltip), isFixed.boolValue, GUILayout.Width(70f));
                    }

                    EditorGUILayout.PropertyField(zone.FindPropertyRelative("container"));
                    if (!World.HasValidContainer(i))
                        EditorGUILayout.HelpBox("Assign a direct child of this object that no other zone uses.", MessageType.Warning);

                    DrawSides(zone.FindPropertyRelative("sides"));
                }
            }
        }

        private static void DrawSides(SerializedProperty sides)
        {
            float labelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 26f;
            for (int row = 0; row < 2; row++)
                using (new EditorGUILayout.HorizontalScope())
                    for (int i = row * 3; i < row * 3 + 3; i++)
                        EditorGUILayout.PropertyField(sides.GetArrayElementAtIndex(i),
                            new GUIContent(SideLabels[i], "Plug on this side while the zone is at 0°."),
                            GUILayout.MinWidth(60f));
            EditorGUIUtility.labelWidth = labelWidth;
        }

        private void DrawZoneRotation()
        {
            Header("Zone Rotation");
            for (int i = 0; i < World.Zones.Count; i++)
            {
                HexZone zone = World.Zones[i];
                using (new EditorGUILayout.HorizontalScope())
                {
                    ZoneLabel(i, zone.isFixed ? $"{zone.name} (fixed)" : zone.name);
                    using (new EditorGUI.DisabledScope(zone.isFixed))
                        for (int b = 0; b < StateButtonOrder.Length; b++)
                        {
                            int state = StateButtonOrder[b];
                            GUIStyle style = b == 0 ? EditorStyles.miniButtonLeft
                                : b == 1 ? EditorStyles.miniButtonMid : EditorStyles.miniButtonRight;
                            bool isOn = zone.state == state;
                            bool pressed = GUILayout.Toggle(isOn, new GUIContent(StateIcons[state], StateNames[state]),
                                style, GUILayout.Width(44f));
                            if (!pressed || isOn) continue;

                            var vertex = (HexVertex)i;
                            _pending = () => Modify("Rotate Hex Zone", w => w.SetZoneState(vertex, state));
                        }
                }
            }
        }

        private void DrawCombinations()
        {
            int count = _combinations.arraySize;
            Header($"Combinations ({count})");
            if (count == 0) return;

            // Only visible rows are drawn: six free zones give 729.
            Rect view = GUILayoutUtility.GetRect(0f, Mathf.Min(count, MaxVisibleRows) * RowHeight, GUILayout.ExpandWidth(true));
            float barWidth = count > MaxVisibleRows ? 15f : 0f;
            var content = new Rect(0f, 0f, view.width - barWidth, count * RowHeight);

            Vector2 scroll = GUI.BeginScrollView(view, _scroll, content);
            if (scroll != _scroll)
            {
                // Rows reuse control ids, so a focused name field must not follow the scroll.
                GUI.FocusControl(null);
                _scroll = scroll;
            }

            int active = World.CurrentCombination;
            bool stale = World.NeedsCalculate;
            int first = Mathf.Clamp((int)(_scroll.y / RowHeight), 0, count - 1);
            int last = Mathf.Min(count - 1, first + MaxVisibleRows);
            for (int i = first; i <= last; i++)
                DrawCombinationRow(new Rect(0f, i * RowHeight, content.width, RowHeight), i, i == active, stale);

            GUI.EndScrollView();
        }

        private void DrawCombinationRow(Rect row, int index, bool isActive, bool stale)
        {
            if (isActive) EditorGUI.DrawRect(row, new Color(0.25f, 0.6f, 1f, 0.3f));

            const float labelWidth = 48f, buttonWidth = 44f, gap = 4f;
            float y = row.y + 2f, height = row.height - 4f;
            int code = World.Combinations[index].code;

            GUI.Label(new Rect(row.x + gap, y, labelWidth, height),
                new GUIContent($"{(isActive ? "O" : "I")}  {index + 1:00}", Describe(code, true)),
                isActive ? EditorStyles.boldLabel : EditorStyles.label);

            var field = new Rect(row.x + labelWidth + gap, y, row.width - labelWidth - buttonWidth - gap * 3f, height);
            SerializedProperty nameProperty = _combinations.GetArrayElementAtIndex(index).FindPropertyRelative("name");
            nameProperty.stringValue = EditorGUI.TextField(field, nameProperty.stringValue);
            if (string.IsNullOrEmpty(nameProperty.stringValue))
                using (new EditorGUI.DisabledScope(true))
                    GUI.Label(new Rect(field.x + 2f, field.y, field.width - 2f, field.height), Describe(code, false), EditorStyles.miniLabel);

            using (new EditorGUI.DisabledScope(isActive || stale))
                if (GUI.Button(new Rect(row.xMax - buttonWidth, y, buttonWidth, height), "Set"))
                    _pending = () => ConfirmAndApply(index);
        }

        private void ConfirmAndApply(int index)
        {
            string title = World.Combinations[index].name;
            if (string.IsNullOrEmpty(title)) title = $"combination {index + 1:00}";
            if (EditorUtility.DisplayDialog("Set combination",
                    $"Set all zones to \"{title}\"?\n\nThe current configuration will be lost if you proceed.",
                    "Proceed", "Cancel"))
                Modify("Set Hex Combination", w => w.ApplyCombination(index));
        }

        // ---------------------------------------------------------------- Diagram

        private void DrawDiagram()
        {
            Header("Current Configuration");
            Rect area = GUILayoutUtility.GetRect(0f, 280f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;

            EditorGUI.DrawRect(area, new Color(0.38f, 0.38f, 0.38f));
            // In units of one zone's corner radius, the whole ring reaches 2.6 from the center.
            float radius = Mathf.Min(area.width, area.height) * 0.5f / 2.75f;
            float apothem = radius * Mathf.Sqrt(3f) * 0.5f;

            var letter = new GUIStyle(EditorStyles.boldLabel) { alignment = TextAnchor.MiddleCenter, fontSize = 13 };
            var corners = new Vector3[HexZone.SideCount];
            var bar = new Vector3[4];

            for (int i = 0; i < World.Zones.Count; i++)
            {
                HexZone zone = World.Zones[i];
                Vector2 center = area.center + Direction(i * 60f) * (apothem * 2f);

                for (int c = 0; c < corners.Length; c++)
                    corners[c] = center + Direction(30f + c * 60f) * radius;
                Handles.color = zone.color;
                Handles.DrawAAConvexPolygon(corners);

                for (int side = 0; side < HexZone.SideCount; side++)
                {
                    HexPlug plug = zone.PlugFacing(side, zone.state);
                    if (plug == HexPlug.None) continue;

                    Vector2 outward = Direction(side * 60f);
                    Vector2 along = Direction(side * 60f + 90f) * (radius * 0.14f);
                    Vector2 outer = center + outward * (apothem * 0.98f), inner = center + outward * (apothem * 0.86f);
                    bar[0] = outer - along;
                    bar[1] = outer + along;
                    bar[2] = inner + along;
                    bar[3] = inner - along;

                    Color color = plug == HexPlug.A ? Color.black : plug == HexPlug.B ? Color.white : Color.gray;
                    Handles.color = color;
                    Handles.DrawAAConvexPolygon(bar);
                    DrawLetter(center + outward * (apothem * 0.6f), plug.ToString(), color, letter);
                }

                if (zone.isFixed) DrawLetter(center, "fixed", Color.black, EditorStyles.miniLabel);
            }
            Handles.color = Color.white;
        }

        private static void DrawLetter(Vector2 center, string text, Color color, GUIStyle baseStyle)
        {
            var style = new GUIStyle(baseStyle) { alignment = TextAnchor.MiddleCenter };
            style.normal.textColor = color;
            GUI.Label(new Rect(center.x - 20f, center.y - 10f, 40f, 20f), text, style);
        }

        /// <summary>GUI-space unit vector (y points down) for a clockwise angle from the top.</summary>
        private static Vector2 Direction(float degrees)
        {
            float radians = degrees * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(radians), -Mathf.Cos(radians));
        }

        // ---------------------------------------------------------------- Helpers

        /// <summary>Runs a change on the component and its containers as one undo step.</summary>
        private void Modify(string label, Action<HexWorldLayout> change)
        {
            var objects = new List<UnityEngine.Object> { World };
            foreach (HexZone zone in World.Zones)
                if (zone.container != null) objects.Add(zone.container);

            GUI.FocusControl(null);
            Undo.RecordObjects(objects.ToArray(), label);
            change(World);
            foreach (UnityEngine.Object o in objects)
            {
                EditorUtility.SetDirty(o);
                PrefabUtility.RecordPrefabInstancePropertyModifications(o);
            }
            serializedObject.Update();
        }

        private string Describe(int code, bool full)
        {
            var text = new StringBuilder();
            for (int i = 0; i < World.Zones.Count; i++)
            {
                string zoneName = World.Zones[i].name;
                int state = HexCombination.StateOf(code, i);
                if (full) text.Append(i > 0 ? "\n" : "").Append(zoneName).Append(": ").Append(StateNames[state]);
                else text.Append(i > 0 ? "   " : "").Append(zoneName[0]).Append(' ').Append(StateIcons[state]);
            }
            return text.ToString();
        }

        private void ZoneLabel(int zone, string text)
        {
            Rect swatch = GUILayoutUtility.GetRect(12f, 18f, GUILayout.Width(12f));
            EditorGUI.DrawRect(new Rect(swatch.x, swatch.y + 3f, 12f, 12f), World.Zones[zone].color);
            EditorGUILayout.LabelField(text, EditorStyles.boldLabel, GUILayout.MinWidth(60f));
        }

        private static void Header(string text)
        {
            EditorGUILayout.Space(10f);
            EditorGUILayout.LabelField(text, EditorStyles.boldLabel);
        }
    }
}
