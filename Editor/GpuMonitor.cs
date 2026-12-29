using System;
using System.Runtime.InteropServices;

namespace CodeWizaard.AssetAnalyzer
{
    // Read-only NVML calls. No changes to clocks, power limits or driver settings.
    internal sealed class GpuMonitor : IDisposable
    {
#if UNITY_EDITOR_LINUX
        const string Library = "libnvidia-ml.so.1";
#else
        const string Library = "nvml.dll";
#endif
        [StructLayout(LayoutKind.Sequential)] struct Utilization { public uint gpu, memory; }
        [StructLayout(LayoutKind.Sequential)] struct Memory { public ulong total, free, used; }
        [DllImport(Library)] static extern int nvmlInit_v2();
        [DllImport(Library)] static extern int nvmlShutdown();
        [DllImport(Library)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport(Library)] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temperature);
        [DllImport(Library)] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out Memory info);
        [DllImport(Library)] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization util);

        bool initialized, cooling;
        double next;
        int index = -1;
        internal bool Available { get; private set; }
        internal int Temperature { get; private set; }
        internal int Load { get; private set; }
        internal int Free { get; private set; }
        internal string Readout => Available ? $"GPU {index}   {Load}%   ·   {Temperature} °C   ·   {Free} MiB free" : "NVML unavailable";

        internal void Poll(int device, double now)
        {
            if (index == device && now < next) return;
            index = device;
            next = now + 1;
            Available = false;
#if UNITY_EDITOR_WIN || UNITY_EDITOR_LINUX
            try
            {
                if (!initialized) initialized = nvmlInit_v2() == 0;
                if (!initialized || nvmlDeviceGetHandleByIndex_v2((uint)device, out IntPtr gpu) != 0 ||
                    nvmlDeviceGetTemperature(gpu, 0, out uint degrees) != 0 ||
                    nvmlDeviceGetMemoryInfo(gpu, out Memory memory) != 0 ||
                    nvmlDeviceGetUtilizationRates(gpu, out Utilization usage) != 0) return;
                Temperature = (int)degrees;
                Load = (int)usage.gpu;
                Free = (int)(memory.free / 1048576);
                Available = true;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is BadImageFormatException)
            {
                next = now + 15;
            }
#endif
        }

        internal bool Hot(int limit)
        {
            cooling = NeedsCooling(cooling, Temperature, limit);
            return cooling;
        }

        internal static bool NeedsCooling(bool wasHot, int temperature, int limit) =>
            temperature >= limit || (wasHot && temperature > limit - 5);

        public void Dispose()
        {
            if (initialized) nvmlShutdown();
            initialized = false;
            Available = false;
            index = -1;
        }
    }
}
