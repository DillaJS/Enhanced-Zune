using System;
using System.Collections;
using System.Collections.Generic;
using Microsoft.Iris;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    // Only the individual video draft uses this descriptor. The static native
    // key and numeric database field remain the stock episode number.
    internal sealed class SpecialEpisodeNumberDescriptor : IntPropertyDescriptor
    {
        internal List<string> PendingIdentities;
        internal bool PendingSpecial;

        internal SpecialEpisodeNumberDescriptor(PropertyDescriptor original)
            : base(original.DescriptorName, original.MultiValueString, original.UnknownString, original.MaxTextLength)
        {
        }

        public override bool IsValidInternal(string value)
        {
            return EpisodeSpecial.IsLabel(value) || base.IsValidInternal(value);
        }
    }

    internal static class EpisodeNumberEdit
    {
        internal static void Prepare(MetadataEditMedia draft)
        {
            if (!(draft is MetadataEditVideo)) return;
            PropertyDescriptor key = MetadataEditMedia.EpisodeNumberDescriptor;
            MetadataEditProperty old = draft.GetProperty(key);
            if (old == null || old.Descriptor is SpecialEpisodeNumberDescriptor) return;

            IList items = DraftAggregation.mediaList.GetValue(draft) as IList;
            IDictionary map = DraftAggregation.propertyMap.GetValue(draft) as IDictionary;
            if (items == null || map == null) throw new InvalidOperationException("The video episode field is unavailable.");

            int specialCount = 0;
            foreach (object item in items)
            {
                DataProviderObject video = item as DataProviderObject;
                if (video != null && EpisodeSpecial.IsSpecial(video)) specialCount++;
            }

            string original = old.OriginalValue;
            if (specialCount > 0)
                original = specialCount == items.Count ? EpisodeSpecial.Label : old.Descriptor.MultiValueString;
            SpecialEpisodeNumberDescriptor descriptor = new SpecialEpisodeNumberDescriptor(old.Descriptor);
            MetadataEditProperty replacement = (MetadataEditProperty)DraftAggregation.propertyConstructor.Invoke(
                new object[] { descriptor, original });
            if (old.State != null) replacement.State = old.State;
            if (old.Modified) replacement.Value = old.Value;
            replacement.ExternalError = old.ExternalError;
            map[key] = replacement;
        }

        internal static bool Capture(MetadataEditMedia draft)
        {
            MetadataEditProperty property = GetProperty(draft);
            SpecialEpisodeNumberDescriptor descriptor = property == null ? null :
                property.Descriptor as SpecialEpisodeNumberDescriptor;
            if (descriptor == null) return true;
            descriptor.PendingIdentities = null;
            if (!property.Modified) return true;

            bool special = EpisodeSpecial.IsLabel((property.Value ?? "").Trim());
            if (special) property.Value = EpisodeSpecial.Label;
            if (!property.Modified) return true;

            IList items = DraftAggregation.mediaList.GetValue(draft) as IList;
            List<string> identities = new List<string>();
            if (items == null || items.Count == 0) return !special;
            foreach (object item in items)
            {
                string identity = EpisodeSpecial.GetIdentity(item as DataProviderObject);
                if (identity == null)
                {
                    if (special) return false;
                }
                else identities.Add(identity);
            }

            descriptor.PendingSpecial = special;
            descriptor.PendingIdentities = identities;
            return true;
        }

        internal static void Saved(MetadataEditMedia draft)
        {
            SpecialEpisodeNumberDescriptor descriptor = GetDescriptor(draft);
            if (descriptor == null || descriptor.PendingIdentities == null) return;
            List<string> identities = descriptor.PendingIdentities;
            descriptor.PendingIdentities = null;
            foreach (string identity in identities)
                EpisodeSpecial.Mark(identity, descriptor.PendingSpecial);
        }

        internal static void Discard(MetadataEditMedia draft)
        {
            SpecialEpisodeNumberDescriptor descriptor = GetDescriptor(draft);
            if (descriptor != null) descriptor.PendingIdentities = null;
        }

        private static MetadataEditProperty GetProperty(MetadataEditMedia draft)
        {
            return draft is MetadataEditVideo ? draft.GetProperty(MetadataEditMedia.EpisodeNumberDescriptor) : null;
        }

        private static SpecialEpisodeNumberDescriptor GetDescriptor(MetadataEditMedia draft)
        {
            MetadataEditProperty property = GetProperty(draft);
            return property == null ? null : property.Descriptor as SpecialEpisodeNumberDescriptor;
        }
    }
}
