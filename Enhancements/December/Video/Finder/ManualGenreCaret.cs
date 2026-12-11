using System;
using System.Reflection;

namespace EnhancedZune.VideoInfo
{
    internal static class VideoGenreCaret
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static void Configure(object comboUi)
        {
            try
            {
                object directCaret = FindView(Read(comboUi, "RootItem"), "DxCaret");
                if (directCaret == null) return;
                object solidCaret = FindView(Read(directCaret, "Parent"), "GdiCaret");
                object color = Read(solidCaret, "Background");
                if (color == null) return;

                // Preserve the native caret's layout, focus bindings and blink animation.
                // Replace the DirectX-only background inversion with the standard solid color.
                FindProperty(directCaret.GetType(), "Effect").SetValue(directCaret, null, null);
                FindProperty(directCaret.GetType(), "Content").SetValue(directCaret, null, null);
                FindProperty(directCaret.GetType(), "Background").SetValue(directCaret, color, null);
            }
            catch (Exception error)
            {
                FeatureLog.Error("set the solid video genre caret", error);
            }
        }

        private static object FindView(object view, string name)
        {
            if (view == null || Equals(Read(view, "Name"), name)) return view;
            object hosted = FindView(Read(Read(view, "ChildUI"), "RootItem"), name);
            if (hosted != null) return hosted;
            for (object child = Read(view, "FirstChild"); child != null; child = Read(child, "NextSibling"))
            {
                object match = FindView(child, name);
                if (match != null) return match;
            }
            return null;
        }

        private static object Read(object instance, string name)
        {
            if (instance == null) return null;
            PropertyInfo property = FindProperty(instance.GetType(), name);
            return property == null ? null : property.GetValue(instance, null);
        }

        private static PropertyInfo FindProperty(Type type, string name)
        {
            for (; type != null; type = type.BaseType)
            {
                PropertyInfo property = type.GetProperty(name, Members | BindingFlags.DeclaredOnly);
                if (property != null) return property;
            }
            return null;
        }
    }
}
