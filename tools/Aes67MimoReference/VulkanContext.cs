using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Aes67MimoReference;

/// <summary>Minimal compute-only Vulkan context used by the reference prototype.</summary>
public sealed unsafe class VulkanContext : IDisposable
{
    private const ulong VkWholeSize = ~0UL;

    public VkInstance Instance { get; private set; }
    public VkPhysicalDevice PhysicalDevice { get; private set; }
    public VkDevice Device { get; private set; }
    public VkQueue Queue { get; private set; }
    public VkCommandPool CommandPool { get; private set; }
    public VkCommandBuffer CommandBuffer { get; private set; }
    public VkFence Fence { get; private set; }
    public VkInstanceApi InstanceApi { get; private set; } = null!;
    public VkDeviceApi Api { get; private set; } = null!;
    public VkPhysicalDeviceMemoryProperties MemoryProperties { get; private set; }
    public string DeviceName { get; private set; } = "";
    public string DeviceType { get; private set; } = "";
    public string ApiVersion { get; private set; } = "";
    public uint QueueFamilyIndex { get; private set; }
    public int ComputeQueueCount { get; private set; }

    public static VulkanContext Create(string? deviceNamePreference = null, bool verbose = false)
    {
        var ctx = new VulkanContext();
        try
        {
            ctx.Init(deviceNamePreference, verbose);
            return ctx;
        }
        catch
        {
            ctx.Dispose();
            throw;
        }
    }

   private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"{operation} failed: {result}");
    }

   public static void CheckResult(VkResult result, string operation) => Check(result, operation);

    private static string FormatApiVersion(VkVersion version) =>
        $"{(version >> 22) & 0x7f}.{(version >> 12) & 0x3ff}.{version & 0xfff}";

   private void Init(string? deviceNamePreference, bool verbose)
   {
        Check(vkInitialize(), "vkInitialize");

        var appInfo = new VkApplicationInfo
        {
            sType = VkStructureType.ApplicationInfo,
            pApplicationName = (byte*)Marshal.StringToHGlobalAnsi("MiruPlay AES67 MIMO reference"),
            applicationVersion = new VkVersion(1, 0, 0),
            pEngineName = (byte*)Marshal.StringToHGlobalAnsi("Aes67MimoReference"),
            engineVersion = new VkVersion(1, 0, 0),
            apiVersion = new VkVersion(1, 1, 0),
        };
        var instanceInfo = new VkInstanceCreateInfo
        {
            sType = VkStructureType.InstanceCreateInfo,
            pApplicationInfo = &appInfo,
        };
        VkInstance instance;
        Check(vkCreateInstance(&instanceInfo, null, &instance), "vkCreateInstance");
        Instance = instance;
        Marshal.FreeHGlobal((nint)appInfo.pApplicationName);
        Marshal.FreeHGlobal((nint)appInfo.pEngineName);
        InstanceApi = GetApi(Instance);

        uint physicalCount = 0;
        Check(InstanceApi.vkEnumeratePhysicalDevices(&physicalCount, null), "enumerate physical devices");
        if (physicalCount == 0) throw new InvalidOperationException("No Vulkan physical device found.");
        var devices = new VkPhysicalDevice[physicalCount];
        fixed (VkPhysicalDevice* pDevices = devices)
            Check(InstanceApi.vkEnumeratePhysicalDevices(&physicalCount, pDevices), "enumerate physical devices");

        VkPhysicalDevice chosen = default;
        uint chosenComputeIndex = 0;
        foreach (var candidate in devices)
        {
            VkPhysicalDeviceProperties props;
            InstanceApi.vkGetPhysicalDeviceProperties(candidate, &props);
            string name = ReadFixedString(props.deviceName, 256);
            uint familyCount = 0;
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, &familyCount, null);
            var families = new VkQueueFamilyProperties[familyCount];
            fixed (VkQueueFamilyProperties* pFamilies = families)
                InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, &familyCount, pFamilies);
            int computeFamily = -1;
            for (int i = 0; i < families.Length; i++)
            {
                if ((families[i].queueFlags & VkQueueFlags.Compute) != 0)
                {
                    computeFamily = i;
                    break;
                }
            }
            if (verbose)
            {
                Console.WriteLine($"Vulkan device: {name} ({props.deviceType}), api {FormatApiVersion(props.apiVersion)}, driver 0x{props.driverVersion:x}, compute family {computeFamily}, heaps={DescribeHeaps(candidate)}");
            }
            bool matches = string.IsNullOrEmpty(deviceNamePreference) || name.Contains(deviceNamePreference, StringComparison.OrdinalIgnoreCase);
            if (chosen.Handle == 0 && computeFamily >= 0 && matches)
            {
                chosen = candidate;
                chosenComputeIndex = (uint)computeFamily;
                DeviceName = name;
                DeviceType = props.deviceType.ToString();
                ApiVersion = FormatApiVersion(props.apiVersion);
                QueueFamilyIndex = chosenComputeIndex;
                ComputeQueueCount = (int)Math.Min(families[computeFamily].queueCount, 1u);
            }
        }
        if (chosen.Handle == 0) throw new InvalidOperationException("No matching Vulkan compute device found.");
        PhysicalDevice = chosen;
        VkPhysicalDeviceMemoryProperties memoryProperties;
        InstanceApi.vkGetPhysicalDeviceMemoryProperties(PhysicalDevice, &memoryProperties);
        MemoryProperties = memoryProperties;

        float priority = 1.0f;
        var queueInfo = new VkDeviceQueueCreateInfo
        {
            sType = VkStructureType.DeviceQueueCreateInfo,
            queueFamilyIndex = QueueFamilyIndex,
            queueCount = 1,
            pQueuePriorities = &priority,
        };
        var deviceInfo = new VkDeviceCreateInfo
        {
            sType = VkStructureType.DeviceCreateInfo,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = &queueInfo,
        };
        VkDevice device;
        Check(InstanceApi.vkCreateDevice(PhysicalDevice, &deviceInfo, null, &device), "vkCreateDevice");
        Device = device;
        Api = GetApi(Instance, Device);
        VkQueue queue;
        Api.vkGetDeviceQueue(QueueFamilyIndex, 0, &queue);
        Queue = queue;

        var poolInfo = new VkCommandPoolCreateInfo
        {
            sType = VkStructureType.CommandPoolCreateInfo,
            flags = VkCommandPoolCreateFlags.ResetCommandBuffer,
            queueFamilyIndex = QueueFamilyIndex,
        };
        VkCommandPool pool;
        Check(Api.vkCreateCommandPool(&poolInfo, null, &pool), "vkCreateCommandPool");
        CommandPool = pool;
        var allocInfo = new VkCommandBufferAllocateInfo
        {
            sType = VkStructureType.CommandBufferAllocateInfo,
            commandPool = CommandPool,
            level = VkCommandBufferLevel.Primary,
            commandBufferCount = 1,
        };
        VkCommandBuffer cmd;
        Check(Api.vkAllocateCommandBuffers(&allocInfo, &cmd), "vkAllocateCommandBuffers");
        CommandBuffer = cmd;
        var fenceInfo = new VkFenceCreateInfo { sType = VkStructureType.FenceCreateInfo };
        VkFence fence;
        Check(Api.vkCreateFence(&fenceInfo, null, &fence), "vkCreateFence");
        Fence = fence;
    }

    private string DescribeHeaps(VkPhysicalDevice device)
    {
        VkPhysicalDeviceMemoryProperties mp;
        InstanceApi.vkGetPhysicalDeviceMemoryProperties(device, &mp);
        var parts = new List<string>();
        for (int i = 0; i < mp.memoryTypeCount; i++)
        {
            var t = mp.memoryTypes[i];
            if (i < 6) parts.Add($"[{i}] heap{t.heapIndex} {t.propertyFlags}");
        }
        var heaps = new List<string>();
        for (int i = 0; i < mp.memoryHeapCount; i++)
            heaps.Add($"{mp.memoryHeaps[i].size / (1024.0 * 1024 * 1024):F1}GiB{(mp.memoryHeaps[i].flags.HasFlag(VkMemoryHeapFlags.DeviceLocal) ? " local" : "")}");
        return $"types={string.Join(", ", parts)}; heaps={string.Join(", ", heaps)}";
    }

    public static string ReadFixedString(byte* text, int maxLength)
    {
        int len = 0;
        while (len < maxLength && text[len] != 0) len++;
        return Marshal.PtrToStringUTF8((nint)text, len) ?? "";
    }

    public BufferResource CreateBuffer(ulong size, VkBufferUsageFlags usage, VkMemoryPropertyFlags requiredMemoryFlags, bool preferHostCached = false)
    {
        if (size == 0) throw new ArgumentOutOfRangeException(nameof(size));
        var info = new VkBufferCreateInfo
        {
            sType = VkStructureType.BufferCreateInfo,
            size = size,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
        };
        VkBuffer buffer;
        Check(Api.vkCreateBuffer(&info, null, &buffer), $"vkCreateBuffer({size})");
        try
        {
            VkMemoryRequirements requirements;
            Api.vkGetBufferMemoryRequirements(buffer, &requirements);
            VkPhysicalDeviceMemoryProperties localProperties = MemoryProperties;
            uint typeBits = requirements.memoryTypeBits;
            int firstMatch = -1;
            int cachedMatch = -1;
            ulong budgetTypeSize = 0;
            for (int i = 0; i < MemoryProperties.memoryTypeCount; i++)
            {
                if ((typeBits & (1u << i)) == 0) continue;
                var flags = localProperties.memoryTypes[i].propertyFlags;
                if ((flags & requiredMemoryFlags) == requiredMemoryFlags)
                {
                    if (firstMatch < 0) firstMatch = i;
                    if ((flags & VkMemoryPropertyFlags.HostCached) != 0 && cachedMatch < 0) cachedMatch = i;
                }
            }
            int selected = preferHostCached && cachedMatch >= 0 ? cachedMatch : firstMatch;
            if (selected < 0)
                throw new InvalidOperationException($"No Vulkan memory type for buffer size {size} with required flags {requiredMemoryFlags}.");
            budgetTypeSize = localProperties.memoryHeaps[(int)localProperties.memoryTypes[selected].heapIndex].size;
            if (requirements.size > budgetTypeSize)
                throw new InvalidOperationException($"Buffer requires {requirements.size} bytes but heap is {budgetTypeSize} bytes.");
            var allocInfo = new VkMemoryAllocateInfo
            {
                sType = VkStructureType.MemoryAllocateInfo,
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)selected,
            };
            VkDeviceMemory memory;
            Check(Api.vkAllocateMemory(&allocInfo, null, &memory), $"vkAllocateMemory({requirements.size})");
            void* mapped = null;
            bool hostVisible = (localProperties.memoryTypes[selected].propertyFlags & VkMemoryPropertyFlags.HostVisible) != 0;
            if (hostVisible)
            {
                Check(Api.vkMapMemory(memory, 0, VkWholeSize, VkMemoryMapFlags.None, &mapped), "vkMapMemory");
            }
            Check(Api.vkBindBufferMemory(buffer, memory, 0), "vkBindBufferMemory");
            return new BufferResource(this, buffer, memory, size, mapped, selected);
        }
        catch
        {
            Api.vkDestroyBuffer(buffer, null);
            throw;
        }
    }

    public BufferResource CreateDeviceStorage(ulong size) =>
        CreateBuffer(size, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst, VkMemoryPropertyFlags.DeviceLocal);

    public BufferResource CreateHostStaging(ulong size, bool storageUsage = false, bool preferCached = false) =>
        CreateBuffer(size, (storageUsage ? VkBufferUsageFlags.StorageBuffer : 0) | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, preferCached);

    public void Barrier(VkCommandBuffer cmd, VkPipelineStageFlags srcStage, VkAccessFlags srcAccess, VkPipelineStageFlags dstStage, VkAccessFlags dstAccess)
    {
        var barrier = new VkMemoryBarrier
        {
            sType = VkStructureType.MemoryBarrier,
            srcAccessMask = srcAccess,
            dstAccessMask = dstAccess,
        };
        Api.vkCmdPipelineBarrier(cmd, srcStage, dstStage, 0, 1, &barrier, 0, null, 0, null);
    }

    public void Execute(Action<VkCommandBuffer> record)
    {
        VkFence fence = Fence;
        Check(Api.vkResetFences(1, &fence), "vkResetFences");
        Check(Api.vkResetCommandBuffer(CommandBuffer, VkCommandBufferResetFlags.None), "vkResetCommandBuffer");
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.CommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlags.OneTimeSubmit,
        };
        Check(Api.vkBeginCommandBuffer(CommandBuffer, &begin), "vkBeginCommandBuffer");
        record(CommandBuffer);
        Check(Api.vkEndCommandBuffer(CommandBuffer), "vkEndCommandBuffer");
        VkCommandBuffer cmd = CommandBuffer;
        var submit = new VkSubmitInfo
        {
            sType = VkStructureType.SubmitInfo,
            commandBufferCount = 1,
            pCommandBuffers = &cmd,
        };
        Check(Api.vkQueueSubmit(Queue, 1, &submit, fence), "vkQueueSubmit");
        Check(Api.vkWaitForFences(1, &fence, true, ulong.MaxValue), "vkWaitForFences");
    }

    public void WaitIdle()
    {
        Check(Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
    }

    public void Dispose()
    {
        try
        {
            if (Device.Handle != 0)
            {
                try { Api.vkDeviceWaitIdle(); } catch { }
                if (Fence.Handle != 0) Api.vkDestroyFence(Fence, null);
                if (CommandPool.Handle != 0) Api.vkDestroyCommandPool(CommandPool, null);
                Api.vkDestroyDevice();
            }
        }
        catch { /* best-effort cleanup */ }
        if (Instance.Handle != 0)
        {
            try { InstanceApi.vkDestroyInstance(); } catch { }
        }
        Device = default;
        Instance = default;
    }
}

public sealed unsafe class BufferResource : IDisposable
{
    private readonly VulkanContext _ctx;
    public VkBuffer Buffer { get; private set; }
    public VkDeviceMemory Memory { get; private set; }
    public ulong Size { get; }
    public byte* Mapped { get; private set; }
    public int MemoryTypeIndex { get; }

    internal BufferResource(VulkanContext ctx, VkBuffer buffer, VkDeviceMemory memory, ulong size, void* mapped, int memoryTypeIndex)
    {
        _ctx = ctx;
        Buffer = buffer;
        Memory = memory;
        Size = size;
        Mapped = (byte*)mapped;
        MemoryTypeIndex = memoryTypeIndex;
    }

    public void CopyToMapped(ReadOnlySpan<float> data)
    {
        if (Mapped == null) throw new InvalidOperationException("Buffer is not host mapped.");
        ulong bytes = (ulong)data.Length * sizeof(float);
        if (bytes > Size) throw new ArgumentOutOfRangeException(nameof(data));
        fixed (float* src = data)
            System.Buffer.MemoryCopy(src, Mapped, Size, bytes);
    }

    public void CopyFromMapped(Span<float> destination)
    {
        if (Mapped == null) throw new InvalidOperationException("Buffer is not host mapped.");
        ulong bytes = (ulong)destination.Length * sizeof(float);
        if (bytes > Size) throw new ArgumentOutOfRangeException(nameof(destination));
        fixed (float* dst = destination)
            System.Buffer.MemoryCopy(Mapped, dst, bytes, bytes);
    }

    public Span<float> AsFloatSpan()
    {
        if (Mapped == null) throw new InvalidOperationException("Buffer is not host mapped.");
        return new Span<float>(Mapped, (int)(Size / sizeof(float)));
    }

    public void Dispose()
    {
        if (Buffer.Handle != 0) _ctx.Api.vkDestroyBuffer(Buffer, null);
        if (Memory.Handle != 0) _ctx.Api.vkFreeMemory(Memory, null);
        Buffer = default;
        Memory = default;
        Mapped = null;
    }
}
