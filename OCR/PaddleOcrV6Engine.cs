using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using Sdcb.SimdPaddleOCR;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Sorting;
using SkiaSharp;
using CoreOcrResult = ShawMuOCR.Core.OCR.OcrResult;

namespace ShawMuOCR.OCR;

public sealed record OcrBackendProbeInfo(
    bool AutoSelectsGpu,
    bool HasVulkanDevice,
    string? GpuDeviceName,
    bool SupportsCoopMatrix,
    uint SubgroupMin,
    int ManualSelectedGpuIndex = -1)
{
    public string AutoResolvedMode => AutoSelectsGpu ? "GPU" : "CPU";

    public string AutoResolvedDisplayText => AutoSelectsGpu
        ? (!string.IsNullOrWhiteSpace(GpuDeviceName)
            ? $"GPU 加速 (Vulkan · {GpuDeviceName})"
            : "GPU 加速 (Vulkan)")
        : "纯 CPU (AVX2 SIMD)";

    public string AutoDecisionReason => ManualSelectedGpuIndex >= 0 && AutoSelectsGpu
        ? $"已手动指定物理显卡 (设备 #{ManualSelectedGpuIndex} · {GpuDeviceName})"
        : AutoSelectsGpu
            ? (SupportsCoopMatrix
                ? "支持硬件协作矩阵 (CoopMatrix)"
                : $"支持 Wave{SubgroupMin} 子群并行 (SubgroupMin={SubgroupMin}≥32)")
            : (HasVulkanDevice && !string.IsNullOrWhiteSpace(GpuDeviceName)
                ? $"核显 {GpuDeviceName} 无协作矩阵且 SubgroupMin={SubgroupMin}<32，已自动优选 CPU（如需强制使用可切换至 GPU 加速或手动指定显卡）"
                : "未检测到满足条件的 Vulkan GPU，已自动优选 CPU");
}

public sealed record DiscoveredGpuDevice(
    int Index,
    string Name,
    bool SupportsCoopMatrix,
    uint SubgroupMin,
    uint VendorId,
    uint DeviceType = 0)
{
    public bool IsDiscrete => DeviceType == 2 || (DeviceType == 0 && (SupportsCoopMatrix || VendorId == 4318));
    public bool IsIntegrated => DeviceType == 1 || (DeviceType == 0 && !IsDiscrete && (VendorId == 4098 || VendorId == 32902));

    public string TypeTag =>
        DeviceType == 2 ? "独显" :
        DeviceType == 1 ? "核显" :
        SupportsCoopMatrix || VendorId == 4318 ? "独显" :
        (VendorId == 4098 || VendorId == 32902) ? "核显" : "GPU";

    public string DisplayName =>
        Index < 0
            ? "自动选择 (默认 · 优先独立显卡)"
            : $"[{TypeTag}] {Name} (设备 #{Index}" +
              (SupportsCoopMatrix ? " · 硬件矩阵" :
               SubgroupMin >= 32 ? $" · Wave{SubgroupMin}" : string.Empty) + ")";
}

public sealed partial class PaddleOcrV6Engine : IOcrEngine
{
    private static OcrBackendProbeInfo? s_cachedProbeInfo;
    private static IReadOnlyList<DiscoveredGpuDevice>? s_cachedDiscoveredGpus;
    private static int s_currentSelectedGpuIndex = -1;
    private static readonly object s_probeLock = new();
    private readonly PaddleOcrAll _ocr;
    private readonly IOcrTextSorter _sorter;
    private readonly int _maxSideLen;
    private bool _disposed;

    static PaddleOcrV6Engine()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SIMD_OCR_VK_PRIORITY")))
        {
            Environment.SetEnvironmentVariable("SIMD_OCR_VK_PRIORITY", "off");
        }
    }

    public string ModelName { get; }
    public OcrBackend ConfiguredBackend { get; }
    public string BackendMode { get; }
    public int SelectedGpuIndex { get; }

    public PaddleOcrV6Engine(
        string modelName = "PP-OCRv6_small",
        IOcrTextSorter? sorter = null,
        bool enableAngle = true,
        int maxSideLen = 1280,
        string? customDirectory = null,
        ExternalPaddleModelInfo? externalModel = null,
        string ocrBackend = "Auto",
        int selectedGpuIndex = -1)
    {
        ModelName = modelName;
        _sorter = sorter ?? new DefaultOcrTextSorter();
        _maxSideLen = maxSideLen > 0 ? maxSideLen : 1280;
        SelectedGpuIndex = selectedGpuIndex;

        var backend = ParseOcrBackend(ocrBackend);
        ConfiguredBackend = backend;
        BackendMode = backend switch
        {
            OcrBackend.Cpu => "CPU",
            OcrBackend.Vulkan => "GPU",
            _ => "Auto"
        };

        if (backend != OcrBackend.Cpu)
        {
            try
            {
                SetSelectedGpuIndex(selectedGpuIndex);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PaddleOcrV6Engine] 构造时应用 GPU 索引 ({selectedGpuIndex}) 异常，已安全降级: {ex.Message}");
            }
        }

        // Auto 模式下按产品策略解析实际后端：
        // 1) 手动指定了物理显卡且绑定成功 → 强制 Vulkan；
        // 2) 否则只要探测到可用 GPU（协作矩阵或 SubgroupMin>=32）→ 强制 Vulkan。
        // 2.2.0 库内 Auto 只认 CoopMat16 或 SubgroupMin>=64，这里显式抬到 Vulkan 以覆盖 Wave32 设备。
        var effectiveBackend = backend;
        if (backend == OcrBackend.Auto)
        {
            bool hasBoundManualGpu = selectedGpuIndex >= 0 && s_currentSelectedGpuIndex >= 0;
            if (hasBoundManualGpu || ProbeBackendInfo().AutoSelectsGpu)
            {
                effectiveBackend = OcrBackend.Vulkan;
            }
        }

        var options = CreatePaddleOcrOptions(enableAngle, _maxSideLen, effectiveBackend);

        string detPath;
        string recPath;
        string? dictPath;
        string? clsPath;

        if (externalModel != null)
        {
            detPath = externalModel.DetectionPath;
            recPath = externalModel.RecognitionPath;
            dictPath = externalModel.DictionaryPath;
            clsPath = externalModel.ClassificationPath;
        }
        else if (!string.IsNullOrWhiteSpace(customDirectory))
        {
            string targetDir = Path.IsPathRooted(customDirectory)
                ? customDirectory
                : Path.Combine(OcrModelProvider.GetExeDirectory(), customDirectory);

            if (!Directory.Exists(targetDir))
            {
                throw new DirectoryNotFoundException($"未找到指定的模型目录: {targetDir}");
            }

            detPath = Directory.GetFiles(targetDir, "*det*.onnx").FirstOrDefault()
                ?? throw new FileNotFoundException($"模型目录 [{targetDir}] 缺少检测模型 (*det*.onnx)");
            recPath = Directory.GetFiles(targetDir, "*rec*.onnx").FirstOrDefault()
                ?? throw new FileNotFoundException($"模型目录 [{targetDir}] 缺少识别模型 (*rec*.onnx)");
            dictPath = Directory.GetFiles(targetDir, "*dict*.txt").FirstOrDefault()
                ?? Directory.GetFiles(targetDir, "*.txt").FirstOrDefault();
            clsPath = Directory.GetFiles(targetDir, "*cls*.onnx").FirstOrDefault();
        }
        else
        {
            // 默认从本地 models 目录解析模型
            string baseDir = OcrModelProvider.ResolveModelsDirectory();
            string targetDir = ResolveTargetModelDirectory(baseDir, modelName);

            if (!Directory.Exists(targetDir))
            {
                throw new DirectoryNotFoundException(
                    $"[PaddleOcrV6Engine] 未找到模型目录: '{targetDir}'。\n" +
                    $"请确保已将 models 文件夹放置在与主程序同一目录下。");
            }

            detPath = Directory.GetFiles(targetDir, "*det*.onnx").FirstOrDefault()
                ?? throw new FileNotFoundException($"模型目录 [{targetDir}] 缺少检测模型 (*det*.onnx)");
            recPath = Directory.GetFiles(targetDir, "*rec*.onnx").FirstOrDefault()
                ?? throw new FileNotFoundException($"模型目录 [{targetDir}] 缺少识别模型 (*rec*.onnx)");
            dictPath = Directory.GetFiles(targetDir, "*dict*.txt").FirstOrDefault()
                ?? Directory.GetFiles(targetDir, "*.txt").FirstOrDefault();
            clsPath = Directory.GetFiles(targetDir, "*cls*.onnx").FirstOrDefault();
        }

        // 字典与方向分类器兜底策略：若未单独提供，自动在 models 目录下回退查找通用官方字典与方向分类模型
        dictPath ??= FindFallbackDictionaryPath();
        if (string.IsNullOrEmpty(dictPath) || !File.Exists(dictPath))
        {
            throw new FileNotFoundException(
                "[PaddleOcrV6Engine] 未找到 OCR 字符字典文件 (*dict*.txt)。\n" +
                "请检查 models 目录下是否存在 ppocrv6_dict.txt。");
        }

        clsPath ??= FindFallbackClassificationPath();
        if (string.IsNullOrEmpty(clsPath) || !File.Exists(clsPath))
        {
            throw new FileNotFoundException(
                "[PaddleOcrV6Engine] 未找到方向分类模型文件 (*cls*.onnx)。\n" +
                "请检查 models 目录下是否存在 ch_ppocr_mobile_v2.0_cls.onnx。");
        }

        using var detStream = File.OpenRead(detPath);
        using var recStream = File.OpenRead(recPath);
        using var dictStream = File.OpenRead(dictPath);
        using var clsStream = File.OpenRead(clsPath);

        try
        {
            _ocr = PaddleOcrAll.LoadAsync(
                detectionOnnx: detStream,
                classificationOnnx: clsStream,
                recognitionOnnx: recStream,
                dictionaryUtf8: dictStream,
                options: options).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (backend != OcrBackend.Cpu)
        {
            Debug.WriteLine($"[PaddleOcrV6Engine] GPU/Auto 后端初始化异常，自动回退至 CPU 后端: {ex.Message}");
            detStream.Position = 0;
            clsStream.Position = 0;
            recStream.Position = 0;
            dictStream.Position = 0;

            var cpuOptions = CreatePaddleOcrOptions(enableAngle, maxSideLen, OcrBackend.Cpu);
            _ocr = PaddleOcrAll.LoadAsync(
                detectionOnnx: detStream,
                classificationOnnx: clsStream,
                recognitionOnnx: recStream,
                dictionaryUtf8: dictStream,
                options: cpuOptions).GetAwaiter().GetResult();
        }
    }

    public static OcrBackend ParseOcrBackend(string? backend)
    {
        if (string.IsNullOrWhiteSpace(backend))
        {
            return OcrBackend.Auto;
        }

        if (string.Equals(backend, "Auto", StringComparison.OrdinalIgnoreCase) ||
            backend.Contains("Auto", StringComparison.OrdinalIgnoreCase) ||
            backend.Contains("自动", StringComparison.OrdinalIgnoreCase))
        {
            return OcrBackend.Auto;
        }

        if (string.Equals(backend, "GPU", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(backend, "Vulkan", StringComparison.OrdinalIgnoreCase) ||
            backend.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
            backend.Contains("GPU", StringComparison.OrdinalIgnoreCase))
        {
            return OcrBackend.Vulkan;
        }

        return OcrBackend.Cpu;
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.Vulkan.VkBackend", "Sdcb.SimdPaddleOCR")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.Vulkan.VkDevice", "Sdcb.SimdPaddleOCR")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.GpuDeviceInfo", "Sdcb.SimdPaddleOCR")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Vulkan 后端成员通过 DynamicDependency 显式保留")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Vulkan 后端成员通过 DynamicDependency 显式保留")]
    public static OcrBackendProbeInfo ProbeBackendInfo()
    {
        if (s_cachedProbeInfo != null)
        {
            return s_cachedProbeInfo;
        }

        lock (s_probeLock)
        {
            if (s_cachedProbeInfo != null)
            {
                return s_cachedProbeInfo;
            }

            try
            {
                var asm = typeof(PaddleOcrAll).Assembly;
                // 2.2.0 起 Vulkan 后端内部类型迁移到 Sdcb.SimdOnnx.Backends.Vulkan，不能再引用旧命名空间。
                var vkBackendType = asm.GetType("Sdcb.SimdOnnx.Backends.Vulkan.VkBackend");
                if (vkBackendType != null)
                {
                    var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    var instanceFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    var tryGetDefaultMethod = vkBackendType.GetMethod("TryGetDefault", flags);

                    object? backend = null;
                    bool hasBackend = false;
                    if (tryGetDefaultMethod != null)
                    {
                        object?[] callArgs = [null];
                        hasBackend = tryGetDefaultMethod.Invoke(null, callArgs) is true;
                        backend = callArgs[0];
                    }

                    if (hasBackend && backend != null)
                    {
                        string? deviceName = vkBackendType.GetProperty("DeviceName", instanceFlags)?.GetValue(backend) as string;
                        bool coopMatrix = false;
                        uint subgroupMin = 0u;

                        object? vkDevice = vkBackendType.GetField("Dev", instanceFlags)?.GetValue(backend);
                        if (vkDevice != null)
                        {
                            var devType = vkDevice.GetType();
                            deviceName = devType.GetField("DeviceName", instanceFlags)?.GetValue(vkDevice) as string ?? deviceName;
                            coopMatrix = devType.GetField("CoopMat16", instanceFlags)?.GetValue(vkDevice) is true;
                            subgroupMin = devType.GetField("SubgroupMin", instanceFlags)?.GetValue(vkDevice) is uint sg ? sg : 0u;
                        }

                        // 产品策略：Auto 下把 SubgroupMin>=32（含 Wave32 的 RDNA1/2 与 NVIDIA 老卡）也视为可用 GPU。
                        // 由于 2.2.0 库内 Auto 只认 CoopMat16 或 SubgroupMin>=64，构造引擎时会据此强制切换 Vulkan。
                        bool autoSelectsGpu = s_currentSelectedGpuIndex >= 0 || coopMatrix || subgroupMin >= 32;

                        s_cachedProbeInfo = new OcrBackendProbeInfo(
                            AutoSelectsGpu: autoSelectsGpu,
                            HasVulkanDevice: true,
                            GpuDeviceName: deviceName,
                            SupportsCoopMatrix: coopMatrix,
                            SubgroupMin: subgroupMin,
                            ManualSelectedGpuIndex: s_currentSelectedGpuIndex);
                        return s_cachedProbeInfo;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PaddleOcrV6Engine] 探测 Vulkan 后端能力异常: {ex.Message}");
            }

            s_cachedProbeInfo = new OcrBackendProbeInfo(
                AutoSelectsGpu: false,
                HasVulkanDevice: false,
                GpuDeviceName: null,
                SupportsCoopMatrix: false,
                SubgroupMin: 0,
                ManualSelectedGpuIndex: s_currentSelectedGpuIndex);
            return s_cachedProbeInfo;
        }
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.Vulkan.VkDevice", "Sdcb.SimdPaddleOCR")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Preserved via DynamicDependency")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Preserved via DynamicDependency")]
    public static IReadOnlyList<DiscoveredGpuDevice> EnumerateAllGpuDevices()
    {
        if (s_cachedDiscoveredGpus != null)
        {
            return s_cachedDiscoveredGpus;
        }

        lock (s_probeLock)
        {
            if (s_cachedDiscoveredGpus != null)
            {
                return s_cachedDiscoveredGpus;
            }

            var list = EnumeratePhysicalDevicesDirect();

            if (list.Count == 0)
            {
                try
                {
                    var asm = typeof(PaddleOcrAll).Assembly;
                    var vkDeviceType = asm.GetType("Sdcb.SimdOnnx.Backends.Vulkan.VkDevice");
                    if (vkDeviceType != null)
                    {
                        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                        var createMethod = vkDeviceType.GetMethod("Create", flags, [typeof(uint)]);
                        var instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                        for (uint i = 0; i < 8; i++)
                        {
                            try
                            {
                                object? dev = createMethod?.Invoke(null, [i]);
                                if (dev == null) break;

                                try
                                {
                                    string? name = vkDeviceType.GetField("DeviceName", instFlags)?.GetValue(dev) as string;
                                    bool coop = vkDeviceType.GetField("CoopMat16", instFlags)?.GetValue(dev) is true;
                                    uint sg = vkDeviceType.GetField("SubgroupMin", instFlags)?.GetValue(dev) is uint s ? s : 0u;
                                    uint vendor = vkDeviceType.GetField("VendorId", instFlags)?.GetValue(dev) is uint v ? v : 0u;

                                    if (!string.IsNullOrWhiteSpace(name) && !list.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        list.Add(new DiscoveredGpuDevice((int)i, name, coop, sg, vendor));
                                    }
                                }
                                finally
                                {
                                    if (dev is IDisposable d)
                                    {
                                        d.Dispose();
                                    }
                                }
                            }
                            catch
                            {
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PaddleOcrV6Engine] 枚举物理 GPU 设备异常: {ex.Message}");
                }
            }

            s_cachedDiscoveredGpus = list;
            return list;
        }
    }

    private static unsafe List<DiscoveredGpuDevice> EnumeratePhysicalDevicesDirect()
    {
        var list = new List<DiscoveredGpuDevice>();
        try
        {
            var appInfo = new VkApplicationInfo
            {
                SType = 0,
                ApiVersion = (1u << 22) | (2u << 12)
            };
            var ci = new VkInstanceCreateInfo
            {
                SType = 1,
                PApplicationInfo = &appInfo
            };

            if (VulkanNative.vkCreateInstance(&ci, null, out IntPtr instance) == 0 && instance != IntPtr.Zero)
            {
                try
                {
                    uint count = 0;
                    if (VulkanNative.vkEnumeratePhysicalDevices(instance, &count, null) == 0 && count > 0)
                    {
                        if (count > 16) count = 16;
                        IntPtr* devs = stackalloc IntPtr[(int)count];
                        if (VulkanNative.vkEnumeratePhysicalDevices(instance, &count, devs) == 0)
                        {
                            for (uint i = 0; i < count; i++)
                            {
                                IntPtr phys = devs[i];
                                var sgProps = new VkPhysicalDeviceSubgroupProperties { SType = 1000094000u };
                                var sgCtrl = new VkPhysicalDeviceSubgroupSizeControlProperties
                                {
                                    SType = 1000225000u,
                                    PNext = &sgProps
                                };
                                var props2 = new VkPhysicalDeviceProperties2
                                {
                                    SType = 1000059001u,
                                    PNext = &sgCtrl
                                };
                                VulkanNative.vkGetPhysicalDeviceProperties2(phys, &props2);

                                uint deviceType = props2.Properties.DeviceType;
                                if (deviceType == 4) // 跳过纯软件 CPU 光栅化虚拟设备
                                {
                                    continue;
                                }

                                string? name = Marshal.PtrToStringUTF8((IntPtr)props2.Properties.DeviceName);
                                if (string.IsNullOrWhiteSpace(name))
                                {
                                    continue;
                                }

                                uint vendorId = props2.Properties.VendorID;
                                uint sgMin = sgCtrl.MinSubgroupSize > 0 ? sgCtrl.MinSubgroupSize : sgProps.SubgroupSize;

                                bool coop = false;
                                uint extCount = 0;
                                if (VulkanNative.vkEnumerateDeviceExtensionProperties(phys, null, &extCount, null) == 0 && extCount > 0)
                                {
                                    var exts = new VkExtensionProperties[extCount];
                                    fixed (VkExtensionProperties* pExts = exts)
                                    {
                                        if (VulkanNative.vkEnumerateDeviceExtensionProperties(phys, null, &extCount, pExts) == 0)
                                        {
                                            for (uint e = 0; e < extCount; e++)
                                            {
                                                string? extName = Marshal.PtrToStringAnsi((IntPtr)pExts[e].ExtensionName);
                                                if (string.Equals(extName, "VK_KHR_cooperative_matrix", StringComparison.Ordinal))
                                                {
                                                    coop = true;
                                                    break;
                                                }
                                            }
                                        }
                                    }
                                }

                                list.Add(new DiscoveredGpuDevice((int)i, name.Trim(), coop, sgMin, vendorId, deviceType));
                            }
                        }
                    }
                }
                finally
                {
                    VulkanNative.vkDestroyInstance(instance, null);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PaddleOcrV6Engine] 原生枚举 Vulkan 物理显卡异常: {ex.Message}");
        }

        // 2.2.0 的 VkDevice.Create(index) 索引语义：
        // 第一轮只按独显 (DeviceType == 2) 计数；若没有独显，第二轮按所有非 CPU 设备计数。
        // 这里把物理索引换算成实际可传给 Create(index) 的序号，否则多显卡机器会选错设备。
        int discreteCount = list.Count(g => g.DeviceType == 2);
        int discreteOrdinal = 0;
        int nonCpuOrdinal = 0;
        var indexed = new List<DiscoveredGpuDevice>(list.Count);
        foreach (var g in list)
        {
            int selectableIndex = g.DeviceType == 2 && discreteCount > 0
                ? discreteOrdinal++
                : nonCpuOrdinal;
            nonCpuOrdinal++;
            indexed.Add(g with { Index = selectableIndex });
        }

        // 索引冲突时优先保留独显（此时 Create(index) 实际命中的就是独显）
        return indexed
            .GroupBy(g => g.Index)
            .Select(grp => grp.OrderByDescending(x => x.IsDiscrete).First())
            .OrderByDescending(g => g.IsDiscrete)
            .ThenBy(g => g.Index)
            .ToList();
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.Vulkan.VkBackend", "Sdcb.SimdPaddleOCR")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.Vulkan.VkDevice", "Sdcb.SimdPaddleOCR")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdOnnx.Backends.GpuDeviceInfo", "Sdcb.SimdPaddleOCR")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Sdcb.SimdPaddleOCR.OnnxSharp.OcrSessionFactory", "Sdcb.SimdPaddleOCR")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Vulkan 后端成员通过 DynamicDependency 显式保留")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Vulkan 后端成员通过 DynamicDependency 显式保留")]
    public static void SetSelectedGpuIndex(int deviceIndex)
    {
        var allGpus = EnumerateAllGpuDevices();

        // 提前校验物理显卡索引合法性：若無可用 GPU 或索引超出实际物理显卡范围，直接安全返回
        if (deviceIndex >= 0 && (deviceIndex >= allGpus.Count || !allGpus.Any(g => g.Index == deviceIndex)))
        {
            Debug.WriteLine($"[PaddleOcrV6Engine] 忽略越界或不存在的 GPU 索引: {deviceIndex} (当前物理 GPU 数量: {allGpus.Count})");
            return;
        }

        lock (s_probeLock)
        {
            if (s_currentSelectedGpuIndex == deviceIndex)
            {
                return;
            }

            try
            {
                var asm = typeof(PaddleOcrAll).Assembly;
                var vkBackendType = asm.GetType("Sdcb.SimdOnnx.Backends.Vulkan.VkBackend");
                var vkDeviceType = asm.GetType("Sdcb.SimdOnnx.Backends.Vulkan.VkDevice");
                if (vkBackendType == null || vkDeviceType == null)
                {
                    return;
                }

                var staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                var instanceFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var createMethod = vkDeviceType.GetMethod("Create", staticFlags, [typeof(uint)]);
                if (createMethod == null)
                {
                    return;
                }

                // 自动模式 (-1) 与索引 0 在 2.2.0 中都等价于 Create(0)，即优先独显。
                uint createArg = deviceIndex > 0 ? (uint)deviceIndex : 0u;
                object? targetDev = null;
                if (createArg > 0)
                {
                    targetDev = createMethod.Invoke(null, [createArg]);
                    if (targetDev == null)
                    {
                        return;
                    }
                }

                // 2.2.0 的默认后端是单例，构造时固定创建设备 0，无法直接传入索引。
                // 这里新建一个后端实例并替换其 Dev；旧后端/旧设备保持存活、绝不 Dispose，
                // 避免旧 PaddleOcrAll 释放张量缓冲时触发 Vulkan 驱动层 0xC0000005 SEGV 闪退。
                object newBackend = Activator.CreateInstance(vkBackendType, nonPublic: true)!;
                var devField = vkBackendType.GetField("Dev", instanceFlags);
                if (devField == null)
                {
                    return;
                }

                object? defaultDev = devField.GetValue(newBackend);
                if (targetDev == null)
                {
                    targetDev = defaultDev;
                }
                else
                {
                    devField.SetValue(newBackend, targetDev);
                }

                UpdateBackendDeviceInfo(asm, vkBackendType, newBackend, targetDev, instanceFlags);

                vkBackendType.GetField("s_default", staticFlags)?.SetValue(null, newBackend);
                // 上次创建失败会缓存异常并让 Default 永远抛错，这里已成功创建设备，清掉旧错误。
                vkBackendType.GetField("s_createError", staticFlags)?.SetValue(null, null);
                SyncSessionFactoryBackend(asm, newBackend, instanceFlags);

                // 非 0 索引时，新建后端自带的设备 0 并未使用，及时释放避免句柄泄漏。
                if (targetDev != defaultDev && defaultDev is IDisposable disposableDefault)
                {
                    disposableDefault.Dispose();
                }

                s_currentSelectedGpuIndex = deviceIndex;
                s_cachedProbeInfo = null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PaddleOcrV6Engine] 切换指定 GPU 索引 ({deviceIndex}) 异常: {ex.Message}");
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Vulkan 后端类型通过 DynamicDependency 显式保留")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Vulkan 后端类型通过 DynamicDependency 显式保留")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Vulkan 后端类型通过 DynamicDependency 显式保留")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Vulkan 后端类型通过 DynamicDependency 显式保留")]
    private static void UpdateBackendDeviceInfo(Assembly asm, Type vkBackendType, object backend, object? vkDevice, BindingFlags instanceFlags)
    {
        if (vkDevice == null) return;

        var gpuInfoType = asm.GetType("Sdcb.SimdOnnx.Backends.GpuDeviceInfo");
        if (gpuInfoType == null) return;

        var devType = vkDevice.GetType();
        string name = devType.GetField("DeviceName", instanceFlags)?.GetValue(vkDevice) as string ?? "?";
        uint vendorId = devType.GetField("VendorId", instanceFlags)?.GetValue(vkDevice) is uint v ? v : 0u;
        bool storage16 = devType.GetField("StorageBuffer16", instanceFlags)?.GetValue(vkDevice) is true;
        bool coopMat16 = devType.GetField("CoopMat16", instanceFlags)?.GetValue(vkDevice) is true;
        uint subgroupMin = devType.GetField("SubgroupMin", instanceFlags)?.GetValue(vkDevice) is uint min ? min : 0u;
        uint subgroupMax = devType.GetField("SubgroupMax", instanceFlags)?.GetValue(vkDevice) is uint max ? max : 0u;
        bool unifiedMemory = devType.GetField("UnifiedMemory", instanceFlags)?.GetValue(vkDevice) is true;
        ulong deviceLocalHeap = devType.GetField("DeviceLocalHeap", instanceFlags)?.GetValue(vkDevice) is ulong heap ? heap : 0ul;
        bool fp16 = storage16 && !string.Equals(Environment.GetEnvironmentVariable("VK_F16"), "0", StringComparison.Ordinal);

        object? deviceInfo = Activator.CreateInstance(
            gpuInfoType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [name, vendorId, fp16, coopMat16, (int)subgroupMin, (int)subgroupMax, unifiedMemory, deviceLocalHeap],
            culture: null);

        if (deviceInfo != null)
        {
            vkBackendType.GetField("<Device>k__BackingField", instanceFlags)?.SetValue(backend, deviceInfo);
        }
    }

    /// <summary>
    /// OcrSessionFactory 内部用 Lazy 缓存默认 VkBackend，切换显卡后必须同步该缓存，
    /// 否则已经预热的进程仍会继续使用旧显卡。Lazy 尚未求值时交给其工厂重新读取 s_default 即可。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "OcrSessionFactory 通过 DynamicDependency 显式保留")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "OcrSessionFactory 通过 DynamicDependency 显式保留")]
    private static void SyncSessionFactoryBackend(Assembly asm, object newBackend, BindingFlags instanceFlags)
    {
        var factoryType = asm.GetType("Sdcb.SimdPaddleOCR.OnnxSharp.OcrSessionFactory");
        var lazyField = factoryType?.GetField("s_vk", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        object? lazy = lazyField?.GetValue(null);
        if (lazy == null) return;

        var lazyType = lazy.GetType();
        var stateField = lazyType.GetField("_state", instanceFlags);
        var valueField = lazyType.GetField("_value", instanceFlags);
        if (stateField == null || valueField == null) return;

        // .NET 10 的 Lazy<T>：_state 为 null 表示已成功求值，此时直接替换缓存值。
        if (stateField.GetValue(lazy) != null) return;

        valueField.SetValue(lazy, newBackend);
        Thread.MemoryBarrier();
    }

    private static PaddleOcrOptions CreatePaddleOcrOptions(bool enableAngle, int maxSideLen, OcrBackend backend)
    {
        return new PaddleOcrOptions
        {
            UseDirectionClassification = enableAngle,
            Detector = new PaddleOcrDetectorOptions
            {
                LimitSideLength = maxSideLen > 0 ? maxSideLen : 960,
                Backend = backend
            },
            Recognizer = new PaddleOcrRecognizerOptions
            {
                Backend = backend
            },
            Classifier = new PaddleOcrClassifierOptions
            {
                Backend = backend
            }
        };
    }

    private static string ResolveTargetModelDirectory(string baseDir, string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return Path.Combine(baseDir, "PP-OCRv6_small");
        }

        // 1. 如果 modelName 是 Tiny
        if (string.Equals(modelName, "PP-OCRv6_tiny", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("tiny", StringComparison.OrdinalIgnoreCase))
        {
            string tinyDir = Path.Combine(baseDir, "PP-OCRv6_tiny");
            if (Directory.Exists(tinyDir)) return tinyDir;

            string legacyTinyDir = Path.Combine(baseDir, "tiny");
            if (Directory.Exists(legacyTinyDir)) return legacyTinyDir;

            string v6TinyDir = Path.Combine(baseDir, "v6_tiny");
            if (Directory.Exists(v6TinyDir)) return v6TinyDir;
        }

        // 2. 如果 modelName 是 Small 或默认
        if (string.Equals(modelName, "PP-OCRv6_small", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelName, "PP-OCRv6", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("small", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelName, "v6", StringComparison.OrdinalIgnoreCase))
        {
            string smallDir = Path.Combine(baseDir, "PP-OCRv6_small");
            if (Directory.Exists(smallDir)) return smallDir;

            string legacyV6Dir = Path.Combine(baseDir, "v6");
            if (Directory.Exists(legacyV6Dir)) return legacyV6Dir;
        }

        // 3. 如果 modelName 是 Medium
        if (string.Equals(modelName, "PP-OCRv6_medium", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("medium", StringComparison.OrdinalIgnoreCase))
        {
            string mediumDir = Path.Combine(baseDir, "PP-OCRv6_medium");
            if (Directory.Exists(mediumDir)) return mediumDir;

            string legacyMediumDir = Path.Combine(baseDir, "medium");
            if (Directory.Exists(legacyMediumDir)) return legacyMediumDir;
        }

        // 4. 直接子目录匹配
        string direct = Path.Combine(baseDir, modelName);
        if (Directory.Exists(direct)) return direct;

        // 4. 根目录兜底（如果 baseDir 本身就包含 det*.onnx 与 rec*.onnx）
        if (Directory.Exists(baseDir) &&
            Directory.GetFiles(baseDir, "*det*.onnx").Length > 0 &&
            Directory.GetFiles(baseDir, "*rec*.onnx").Length > 0)
        {
            return baseDir;
        }

        // 默认返回 PP-OCRv6_small
        return Path.Combine(baseDir, "PP-OCRv6_small");
    }

    private static string? FindFallbackDictionaryPath()
    {
        string modelsDir = OcrModelProvider.ResolveModelsDirectory();
        if (!Directory.Exists(modelsDir)) return null;

        string smallDict = Path.Combine(modelsDir, "PP-OCRv6_small", "ppocrv6_dict.txt");
        if (File.Exists(smallDict)) return smallDict;

        string v6Dict = Path.Combine(modelsDir, "v6", "ppocrv6_dict.txt");
        if (File.Exists(v6Dict)) return v6Dict;

        string tinyDict = Path.Combine(modelsDir, "PP-OCRv6_tiny", "ppocrv6_dict_tiny.txt");
        if (File.Exists(tinyDict)) return tinyDict;

        string legacyTinyDict = Path.Combine(modelsDir, "tiny", "ppocrv6_dict_tiny.txt");
        if (File.Exists(legacyTinyDict)) return legacyTinyDict;

        var anyDict = Directory.GetFiles(modelsDir, "*dict*.txt", SearchOption.AllDirectories).FirstOrDefault();
        if (anyDict != null) return anyDict;

        return Directory.GetFiles(modelsDir, "*.txt", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static string? FindFallbackClassificationPath()
    {
        string modelsDir = OcrModelProvider.ResolveModelsDirectory();
        if (!Directory.Exists(modelsDir)) return null;

        // 1. models 根目录下的公共共享方向分类模型 (首选)
        string rootCls = Path.Combine(modelsDir, "ch_ppocr_mobile_v2.0_cls.onnx");
        if (File.Exists(rootCls)) return rootCls;

        string simpleRootCls = Path.Combine(modelsDir, "cls.onnx");
        if (File.Exists(simpleRootCls)) return simpleRootCls;

        var anyRootCls = Directory.GetFiles(modelsDir, "*cls*.onnx", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (anyRootCls != null) return anyRootCls;

        // 2. 兼容子文件夹中的 cls 模型
        string smallCls = Path.Combine(modelsDir, "PP-OCRv6_small", "ch_ppocr_mobile_v2.0_cls.onnx");
        if (File.Exists(smallCls)) return smallCls;

        string v6Cls = Path.Combine(modelsDir, "v6", "ch_ppocr_mobile_v2.0_cls.onnx");
        if (File.Exists(v6Cls)) return v6Cls;

        string tinyCls = Path.Combine(modelsDir, "PP-OCRv6_tiny", "ch_ppocr_mobile_v2.0_cls.onnx");
        if (File.Exists(tinyCls)) return tinyCls;

        string legacyTinyCls = Path.Combine(modelsDir, "tiny", "ch_ppocr_mobile_v2.0_cls.onnx");
        if (File.Exists(legacyTinyCls)) return legacyTinyCls;

        return Directory.GetFiles(modelsDir, "*cls*.onnx", SearchOption.AllDirectories).FirstOrDefault();
    }

    public async Task<CoreOcrResult> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(image);

        var sw = Stopwatch.StartNew();
        try
        {
            var bitmap = image.Bitmap;
            if (bitmap == null || bitmap.IsNull || bitmap.Handle == IntPtr.Zero || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return CoreOcrResult.Empty(TimeSpan.Zero);
            }

            // 1. 确定位图格式：优先直通 Bgra8888 (Windows 原生) 与 Rgba8888 原生物理内存
            SKBitmap workingBitmap = bitmap;
            bool disposeWorking = false;

            if (bitmap.ColorType != SKColorType.Bgra8888 && bitmap.ColorType != SKColorType.Rgba8888)
            {
                var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                var converted = new SKBitmap(info);
                using (var canvas = new SKCanvas(converted))
                {
                    canvas.DrawBitmap(bitmap, 0, 0, SKSamplingOptions.Default);
                }
                workingBitmap = converted;
                disposeWorking = true;
            }

            int width = workingBitmap.Width;
            int height = workingBitmap.Height;
            List<OcrTextBlock> blocks;
            try
            {
                var pixelFormat = workingBitmap.ColorType == SKColorType.Rgba8888
                    ? ImagePixelFormat.Rgba32
                    : ImagePixelFormat.Bgra32;

                // 超长/超宽图先切片：检测器会把整图长边压到 MaxSideLen，10000px 高或 20000px 宽的截图
                // 缩完后正文只剩 1~2px，DB 检测无法出框。切片后每块接近方形，文字保持可检大小，
                // 再把各块检测框按切片偏移拼回原图。
                var tiles = OcrVerticalSlicer.PlanTiles(width, height, _maxSideLen);
                if (tiles.Count > 1)
                {
                    Debug.WriteLine($"[PaddleOcrV6Engine] 超长/超宽图切片识别: {width}x{height} → {tiles.Count} 块");
                }

                // 在后台线程调度纯 C# SIMD 推理，确保绝对不阻塞 UI 线程
                // 在工作线程栈上直接获取原生连续像素 Span，零中间内存分配与零拷贝！
                blocks = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (tiles.Count <= 1)
                    {
                        var pixelSpan = workingBitmap.GetPixelSpan();
                        var raw = _ocr.Run(pixelSpan, width, height, format: pixelFormat);
                        return ConvertLinesToBlocks(raw, width, height);
                    }

                    var tileResults = new List<OcrVerticalSlicer.TileResult>(tiles.Count);
                    foreach (var tile in tiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var tileBitmap = CopyRegion(workingBitmap, tile.Left, tile.Top, tile.Width, tile.Height);
                        var raw = _ocr.Run(
                            tileBitmap.GetPixelSpan(),
                            tileBitmap.Width,
                            tileBitmap.Height,
                            format: pixelFormat);
                        tileResults.Add(new OcrVerticalSlicer.TileResult(
                            tile,
                            ConvertLinesToBlocks(raw, tileBitmap.Width, tileBitmap.Height)));
                    }

                    return OcrVerticalSlicer.MergeTiles(tileResults, width, height);
                }, cancellationToken);
            }
            finally
            {
                if (disposeWorking)
                {
                    workingBitmap.Dispose();
                }
            }

            sw.Stop();

            if (blocks.Count == 0)
            {
                return CoreOcrResult.Empty(sw.Elapsed);
            }

            // 按规划文档第十六节要求进行 Y-X 几何拓扑排序拼接
            string formattedText = _sorter.SortAndFormat(blocks);

            return new CoreOcrResult
            {
                Text = formattedText,
                Blocks = blocks,
                Elapsed = sw.Elapsed,
                IsSuccess = true
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return CoreOcrResult.Failed(ex.Message, sw.Elapsed);
        }
    }

    private static List<OcrTextBlock> ConvertLinesToBlocks(PaddleOcrResult rawResult, int width, int height)
    {
        if (rawResult.Lines == null || rawResult.Lines.Length == 0)
        {
            return new List<OcrTextBlock>();
        }

        var blocks = new List<OcrTextBlock>(rawResult.Lines.Length);
        foreach (var line in rawResult.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text))
            {
                continue;
            }

            var box = line.Box;
            var boxPoints = new SKPointI[]
            {
                new((int)Math.Round(box.X1), (int)Math.Round(box.Y1)),
                new((int)Math.Round(box.X2), (int)Math.Round(box.Y2)),
                new((int)Math.Round(box.X3), (int)Math.Round(box.Y3)),
                new((int)Math.Round(box.X4), (int)Math.Round(box.Y4)),
            };

            int minX = (int)Math.Min(Math.Min(box.X1, box.X2), Math.Min(box.X3, box.X4));
            int minY = (int)Math.Min(Math.Min(box.Y1, box.Y2), Math.Min(box.Y3, box.Y4));
            int maxX = (int)Math.Max(Math.Max(box.X1, box.X2), Math.Max(box.X3, box.X4));
            int maxY = (int)Math.Max(Math.Max(box.Y1, box.Y2), Math.Max(box.Y3, box.Y4));

            blocks.Add(new OcrTextBlock
            {
                Text = line.Text,
                Confidence = line.RecognitionScore,
                BoundingBox = new SKRectI(
                    Math.Clamp(minX, 0, width),
                    Math.Clamp(minY, 0, height),
                    Math.Clamp(maxX, 0, width),
                    Math.Clamp(maxY, 0, height)),
                BoxPoints = boxPoints
            });
        }

        return blocks;
    }

    /// <summary>
    /// 从大图中拷贝一块矩形切片。必须独立分配像素内存，不能共享母图的行跨度，
    /// 否则母图释放后切片会变成悬垂引用。
    /// </summary>
    private static SKBitmap CopyRegion(SKBitmap source, int left, int top, int width, int height)
    {
        var info = new SKImageInfo(width, height, source.ColorType, source.AlphaType);
        var tile = new SKBitmap(info);
        using var canvas = new SKCanvas(tile);
        canvas.DrawBitmap(
            source,
            new SKRectI(left, top, left + width, top + height),
            new SKRect(0, 0, width, height),
            SKSamplingOptions.Default);
        return tile;
    }

    public async Task WarmupAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            // 构造 128x64 微型位图并绘制简短字符，空跑 Det 与 Rec 全流水线，将 ONNX 算子与权重热入物理工作集
            using var warmupBmp = new SKBitmap(128, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(warmupBmp))
            {
                canvas.Clear(SKColors.White);
                using var font = new SKFont { Size = 20 };
                using var paint = new SKPaint
                {
                    Color = SKColors.Black,
                    IsAntialias = true
                };
                canvas.DrawText("OCR", 16, 40, SKTextAlign.Left, font, paint);
            }

            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pixelSpan = warmupBmp.GetPixelSpan();
                _ocr.Run(pixelSpan, 128, 64, format: ImagePixelFormat.Bgra32);
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PaddleOcrV6Engine] 引擎预热异常(可安全忽略): {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _ocr.Dispose();
            _disposed = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public uint SType;
        public IntPtr PNext;
        public IntPtr PApplicationName;
        public uint ApplicationVersion;
        public IntPtr PEngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkInstanceCreateInfo
    {
        public uint SType;
        public IntPtr PNext;
        public uint Flags;
        public VkApplicationInfo* PApplicationInfo;
        public uint EnabledLayerCount;
        public IntPtr PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public IntPtr PpEnabledExtensionNames;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkPhysicalDeviceProperties
    {
        public uint ApiVersion;
        public uint DriverVersion;
        public uint VendorID;
        public uint DeviceID;
        public uint DeviceType;
        public fixed byte DeviceName[256];
        public fixed byte PipelineCacheUUID[16];
        public fixed byte LimitsAndSparse[1024];
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkPhysicalDeviceProperties2
    {
        public uint SType;
        public void* PNext;
        public VkPhysicalDeviceProperties Properties;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkPhysicalDeviceSubgroupSizeControlProperties
    {
        public uint SType;
        public void* PNext;
        public uint MinSubgroupSize;
        public uint MaxSubgroupSize;
        public uint MaxComputeWorkgroupSubgroups;
        public uint RequiredSubgroupSizeStages;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkPhysicalDeviceSubgroupProperties
    {
        public uint SType;
        public void* PNext;
        public uint SubgroupSize;
        public uint SupportedStages;
        public uint SupportedOperations;
        public uint QuadOperationsInAllStages;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkExtensionProperties
    {
        public fixed byte ExtensionName[256];
        public uint SpecVersion;
    }

    private static partial class VulkanNative
    {
        [LibraryImport("vulkan-1", EntryPoint = "vkCreateInstance")]
        public static unsafe partial int vkCreateInstance(VkInstanceCreateInfo* pCreateInfo, void* pAllocator, out IntPtr pInstance);

        [LibraryImport("vulkan-1", EntryPoint = "vkDestroyInstance")]
        public static unsafe partial void vkDestroyInstance(IntPtr instance, void* pAllocator);

        [LibraryImport("vulkan-1", EntryPoint = "vkEnumeratePhysicalDevices")]
        public static unsafe partial int vkEnumeratePhysicalDevices(IntPtr instance, uint* pPhysicalDeviceCount, IntPtr* pPhysicalDevices);

        [LibraryImport("vulkan-1", EntryPoint = "vkGetPhysicalDeviceProperties2")]
        public static unsafe partial void vkGetPhysicalDeviceProperties2(IntPtr physicalDevice, VkPhysicalDeviceProperties2* pProperties);

        [LibraryImport("vulkan-1", EntryPoint = "vkEnumerateDeviceExtensionProperties")]
        public static unsafe partial int vkEnumerateDeviceExtensionProperties(IntPtr physicalDevice, byte* pLayerName, uint* pPropertyCount, VkExtensionProperties* pProperties);
    }
}
