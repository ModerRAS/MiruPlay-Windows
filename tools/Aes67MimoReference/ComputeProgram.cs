using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace Aes67MimoReference;

/// <summary>One compute pipeline plus one descriptor set holding storage buffers.</summary>
public sealed unsafe class ComputeProgram : IDisposable
{
    private readonly VulkanContext _ctx;
    private VkDescriptorSetLayout _setLayout;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _pipeline;
    private VkDescriptorPool _pool;
    private VkDescriptorSet _set;
    private readonly int _bindingCount;
    private readonly uint _pushSize;
    public bool IsBound => _set.Handle != 0;

    public ComputeProgram(VulkanContext ctx, string spvPath, int bindingCount, uint pushSize)
    {
        _ctx = ctx;
        _bindingCount = bindingCount;
        _pushSize = pushSize;
        try
        {
            CreateLayout();
            CreatePipeline(spvPath);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateLayout()
    {
        var api = _ctx.Api;
        var bindings = stackalloc VkDescriptorSetLayoutBinding[_bindingCount];
        for (int i = 0; i < _bindingCount; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = (uint)i,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Compute,
            };
        }
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo
        {
            sType = VkStructureType.DescriptorSetLayoutCreateInfo,
            bindingCount = (uint)_bindingCount,
            pBindings = bindings,
        };
        VkDescriptorSetLayout setLayout;
        VulkanContext.CheckResult(api.vkCreateDescriptorSetLayout(&layoutInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
        _setLayout = setLayout;

        var range = new VkPushConstantRange
        {
            stageFlags = VkShaderStageFlags.Compute,
            offset = 0,
            size = _pushSize,
        };
        var pipelineInfo = new VkPipelineLayoutCreateInfo
        {
            sType = VkStructureType.PipelineLayoutCreateInfo,
            setLayoutCount = 1,
            pSetLayouts = &setLayout,
            pushConstantRangeCount = _pushSize > 0 ? 1u : 0u,
            pPushConstantRanges = _pushSize > 0 ? &range : null,
        };
        VkPipelineLayout pipelineLayout;
        VulkanContext.CheckResult(api.vkCreatePipelineLayout(&pipelineInfo, null, &pipelineLayout), "vkCreatePipelineLayout");
        _pipelineLayout = pipelineLayout;
    }

    private void CreatePipeline(string spvPath)
    {
        byte[] bytes = File.ReadAllBytes(spvPath);
        if (bytes.Length == 0 || bytes.Length % 4 != 0) throw new InvalidDataException($"Invalid SPIR-V: {spvPath}");
        var words = new uint[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);
        var api = _ctx.Api;
        nint entryName = Marshal.StringToHGlobalAnsi("main");
        try
        {
            fixed (uint* pWords = words)
            {
                var moduleInfo = new VkShaderModuleCreateInfo
                {
                    sType = VkStructureType.ShaderModuleCreateInfo,
                    codeSize = (nuint)bytes.Length,
                    pCode = pWords,
                };
                VkShaderModule module;
                VulkanContext.CheckResult(api.vkCreateShaderModule(&moduleInfo, null, &module), $"vkCreateShaderModule({spvPath})");
                try
                {
                    var stage = new VkPipelineShaderStageCreateInfo
                    {
                        sType = VkStructureType.PipelineShaderStageCreateInfo,
                        stage = VkShaderStageFlags.Compute,
                        module = module,
                        pName = (byte*)entryName,
                    };
                    var pipelineInfo = new VkComputePipelineCreateInfo
                    {
                        sType = VkStructureType.ComputePipelineCreateInfo,
                        stage = stage,
                        layout = _pipelineLayout,
                    };
                    VkPipeline pipeline;
                    VulkanContext.CheckResult(api.vkCreateComputePipelines(default, 1, &pipelineInfo, null, &pipeline), $"vkCreateComputePipelines({spvPath})");
                    _pipeline = pipeline;
                }
                finally
                {
                    api.vkDestroyShaderModule(module, null);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(entryName);
        }
    }

    public void Bind(params BufferResource[] buffers)
    {
        if (buffers.Length != _bindingCount) throw new ArgumentException($"Expected {_bindingCount} buffers", nameof(buffers));
        var api = _ctx.Api;
        var poolSize = new VkDescriptorPoolSize
        {
            type = VkDescriptorType.StorageBuffer,
            descriptorCount = (uint)_bindingCount,
        };
        var poolInfo = new VkDescriptorPoolCreateInfo
        {
            sType = VkStructureType.DescriptorPoolCreateInfo,
            maxSets = 1,
            poolSizeCount = 1,
            pPoolSizes = &poolSize,
        };
        VkDescriptorPool pool;
        VulkanContext.CheckResult(api.vkCreateDescriptorPool(&poolInfo, null, &pool), "vkCreateDescriptorPool");
        _pool = pool;
        var setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = _setLayout;
        var allocInfo = new VkDescriptorSetAllocateInfo
        {
            sType = VkStructureType.DescriptorSetAllocateInfo,
            descriptorPool = _pool,
            descriptorSetCount = 1,
            pSetLayouts = setLayouts,
        };
        VkDescriptorSet set;
        VulkanContext.CheckResult(api.vkAllocateDescriptorSets(&allocInfo, &set), "vkAllocateDescriptorSets");
        _set = set;

        var infos = new VkDescriptorBufferInfo[_bindingCount];
        var writes = new VkWriteDescriptorSet[_bindingCount];
        for (int i = 0; i < _bindingCount; i++)
        {
            infos[i] = new VkDescriptorBufferInfo
            {
                buffer = buffers[i].Buffer,
                offset = 0,
                range = ~0UL,
            };
            writes[i] = new VkWriteDescriptorSet
            {
                sType = VkStructureType.WriteDescriptorSet,
                dstSet = _set,
                dstBinding = (uint)i,
                dstArrayElement = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
            };
        }
        fixed (VkDescriptorBufferInfo* pInfos = infos)
        fixed (VkWriteDescriptorSet* pWrites = writes)
        {
            for (int i = 0; i < _bindingCount; i++) pWrites[i].pBufferInfo = &pInfos[i];
            api.vkUpdateDescriptorSets((uint)_bindingCount, pWrites, 0, null);
        }
    }

    public void Dispatch(VkCommandBuffer cmd, uint groupsX, uint groupsY, uint groupsZ, void* pushData, uint pushSize)
    {
        if (_set.Handle == 0) throw new InvalidOperationException("ComputeProgram.Bind must be called first.");
        if (pushSize != _pushSize) throw new ArgumentException($"Expected {_pushSize} push constant bytes, got {pushSize}");
        var api = _ctx.Api;
        api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, _pipeline);
        VkDescriptorSet set = _set;
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        if (_pushSize > 0) api.vkCmdPushConstants(cmd, _pipelineLayout, VkShaderStageFlags.Compute, 0, _pushSize, pushData);
        api.vkCmdDispatch(cmd, groupsX, groupsY, groupsZ);
    }

    public void Dispose()
    {
        try
        {
            var api = _ctx.Api;
            if (_pipeline.Handle != 0) api.vkDestroyPipeline(_pipeline, null);
            if (_pipelineLayout.Handle != 0) api.vkDestroyPipelineLayout(_pipelineLayout, null);
            if (_pool.Handle != 0) api.vkDestroyDescriptorPool(_pool, null);
            if (_setLayout.Handle != 0) api.vkDestroyDescriptorSetLayout(_setLayout, null);
        }
        catch { }
        _pipeline = default;
        _pipelineLayout = default;
        _pool = default;
        _setLayout = default;
        _set = default;
    }
}
