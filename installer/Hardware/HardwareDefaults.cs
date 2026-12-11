using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace EnhancedZune.CombinedSetup
{
    internal sealed class HardwareProfile
    {
        internal bool Constrained { get; }
        internal string LogText { get; }

        internal HardwareProfile(bool constrained, string logText)
        {
            Constrained = constrained;
            LogText = logText;
        }
    }

    internal static class HardwareDefaults
    {
        private const ulong ConstrainedMemoryKiB = 8UL * 1024 * 1024;
        private const uint ConstrainedLogicalProcessorCount = 4;
        private const ushort AllProcessorGroups = 0xFFFF;

        internal static HardwareProfile Detect()
        {
            return Classify(ReadPhysicalMemoryKiB(), ReadLogicalProcessorCount());
        }

        internal static HardwareProfile Classify(ulong physicalMemoryKiB, uint logicalProcessors)
        {
            var reasons = new List<string>(2);
            if (physicalMemoryKiB == 0)
                reasons.Add("installed physical memory unavailable");
            else if (physicalMemoryKiB <= ConstrainedMemoryKiB)
                reasons.Add("installed physical memory at or below 8 GiB");

            if (logicalProcessors == 0)
                reasons.Add("logical processor count unavailable");
            else if (logicalProcessors <= ConstrainedLogicalProcessorCount)
                reasons.Add("logical processor count at or below 4");

            bool constrained = reasons.Count != 0;
            string memory = physicalMemoryKiB == 0 ? "unknown" :
                physicalMemoryKiB.ToString(CultureInfo.InvariantCulture) + " KiB";
            string processors = logicalProcessors == 0 ? "unknown" :
                logicalProcessors.ToString(CultureInfo.InvariantCulture);
            string reason = constrained ? string.Join(", ", reasons) :
                "installed physical memory and logical processor count exceed both cutoffs";
            return new HardwareProfile(constrained, string.Format(
                CultureInfo.InvariantCulture,
                "Hardware defaults: {0}. Installed physical memory: {1}. Active logical processors: {2}. Reason: {3}.",
                constrained ? "constrained" : "standard", memory, processors, reason));
        }

        private static ulong ReadPhysicalMemoryKiB()
        {
            try
            {
                ulong memoryKiB;
                return GetPhysicallyInstalledSystemMemory(out memoryKiB) ? memoryKiB : 0;
            }
            catch (EntryPointNotFoundException)
            {
                return 0;
            }
        }

        private static uint ReadLogicalProcessorCount()
        {
            try
            {
                return GetActiveProcessorCount(AllProcessorGroups);
            }
            catch (EntryPointNotFoundException)
            {
                return 0;
            }
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryKiB);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetActiveProcessorCount(ushort groupNumber);
    }
}
