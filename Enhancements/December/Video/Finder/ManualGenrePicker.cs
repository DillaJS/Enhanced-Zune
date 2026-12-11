using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Iris;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    public static partial class ManualGenreEdit
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly MethodInfo wrap = typeof(Application).Assembly
            .GetType("Microsoft.Iris.Markup.AssemblyLoadResult", true)
            .GetMethod("WrapObject", Members, null, new Type[] { typeof(object) }, null);
        private sealed class PickerBinding
        {
            internal readonly WeakReference Selection;
            internal readonly WeakReference Draft;

            internal PickerBinding(object selection, MetadataEditMedia draft)
            {
                Selection = new WeakReference(selection);
                Draft = new WeakReference(draft);
            }
        }

        private static readonly List<PickerBinding> pickerBindings = new List<PickerBinding>();
        private static readonly List<WeakReference> connectedCombos = new List<WeakReference>();

        public static IList BindPicker(StringSet suggestions, MetadataEditMedia draft, object tag)
        {
            try
            {
                if (draft is MetadataEditVideo && tag != null)
                {
                    object selection = NativeProperty(tag, "Selection");
                    if (selection != null && FindPickerDraft(selection) == null)
                        pickerBindings.Add(new PickerBinding(selection, draft));
                }
            }
            catch (Exception error) { FeatureLog.Error("bind manual video genre picker", error); }
            return VideoGenres.PickerSuggestions(suggestions);
        }

        public static void BindCoreCombo(object host, object selection)
        {
            if (host == null || selection == null) return;
            Application.DeferredInvoke(delegate(object ignored)
            {
                try
                {
                    MetadataEditMedia draft = FindPickerDraft(selection);
                    if (draft == null) return;
                    object combo = Property(host, "ChildUI");
                    if (combo == null) return;
                    for (int index = connectedCombos.Count - 1; index >= 0; index--)
                    {
                        object other = connectedCombos[index].Target;
                        if (other == null) connectedCombos.RemoveAt(index);
                        else if (ReferenceEquals(other, combo)) return;
                    }
                    new Picker(combo, draft).Attach();
                    connectedCombos.Add(new WeakReference(combo));
                    VideoGenreCaret.Configure(combo);
                }
                catch (Exception error) { FeatureLog.Error("attach manual video genre picker", error); }
            }, null);
        }

        private static MetadataEditMedia FindPickerDraft(object selection)
        {
            MetadataEditMedia result = null;
            for (int index = pickerBindings.Count - 1; index >= 0; index--)
            {
                PickerBinding binding = pickerBindings[index];
                object key = binding.Selection.Target;
                MetadataEditMedia draft = binding.Draft.Target as MetadataEditMedia;
                if (key == null || draft == null) pickerBindings.RemoveAt(index);
                else if (ReferenceEquals(key, selection)) result = draft;
            }
            return result;
        }

        private static object Property(object instance, string name)
        {
            if (instance == null) return null;
            PropertyInfo property = instance.GetType().GetProperty(name, Members);
            return property == null ? null : property.GetValue(instance, null);
        }

        private static object NativeProperty(object ui, string name)
        {
            return ui.GetType().GetMethod("GetProperty", Members, null, new Type[] { typeof(string) }, null)
                .Invoke(ui, new object[] { name });
        }

        private sealed class Picker
        {
            private readonly MetadataEditMedia draft;
            private readonly object combo;
            private object stockChosen;

            internal Picker(object combo, MetadataEditMedia draft)
            {
                this.combo = combo;
                this.draft = draft;
            }

            internal void Attach()
            {
                stockChosen = NativeProperty(combo, "ItemChosen");
                Command command = new Command(null, Picked);
                command.Priority = InvokePolicy.Synchronous;
                combo.GetType().GetMethod("SetProperty", Members, null, new Type[] { typeof(string), typeof(object) }, null)
                    .Invoke(combo, new object[] { "ItemChosen", wrap.Invoke(null, new object[] { command }) });
            }

            private void Picked(object sender, EventArgs args)
            {
                try
                {
                    object selection = NativeProperty(combo, "SelectionManager");
                    string selected = Property(selection, "SelectedItem") as string;
                    if (String.IsNullOrEmpty(selected)) return;
                    MetadataEditProperty genre = GetGenre(draft);
                    if (genre == null) return;
                    selection.GetType().GetMethod("Clear", Members, null, Type.EmptyTypes, null).Invoke(selection, null);
                    Choose(draft, selected);
                    object edit = NativeProperty(combo, "EditData");
                    edit.GetType().GetProperty("Value", Members).SetValue(edit, genre.Value, null);
                }
                catch (Exception error) { FeatureLog.Error("choose manual video genre", error); }
                finally
                {
                    try
                    {
                        if (stockChosen != null)
                            stockChosen.GetType().GetMethod("Invoke", Members, null, Type.EmptyTypes, null)
                                .Invoke(stockChosen, null);
                    }
                    catch (Exception error) { FeatureLog.Error("complete manual video genre choice", error); }
                }
            }
        }
    }
}
