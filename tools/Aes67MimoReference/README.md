# AES67 MIMO FIR 参考实现（Vulkan）

这是 AES67 GPU MIMO FIR 设计 v0.1（设计原件未随本实验分支导入）的独立参考实现／研究原型，用于在设计进入 mpv/AO 集成前，把公式、时间线和真实 Vulkan 行为跑通。它不是产品代码，也没有接入 mpv、`ao_aes67` 或 `aes67-tx`。

完整复核实测结果与问题清单见 [设计复核报告](../../docs/aes67-gpu-mimo-design-review.md)。

## 已实现

- **CPU float64 基准**：直接零相位卷积、均匀分区 FDL、零相位时间线切片、EOF 补零公式。
- **真实 Vulkan Compute 引擎**（`GpuFirEngine`）：
  - 16×16 稠密实数 FIR；总规模由 `L × 256` 决定。
  - 长度 `2P` 的 radix-2 复数 FFT；实数输入用复数 FFT 计算，保存 `0..P` 半谱，逆变换前重建共轭对称。
  - 均匀分区 overlap-save FDL：`Y[o,b] = Σ_r Σ_i H[r,o,i,b] · X[i,m-r,b]`，取 IFFT 后半块得到因果输出 `y[mP..(m+1)P)`。
  - 分区 `P ∈ {4096, 8192, 32768}`，批处理 `Q ∈ {1, 2, 4, 8}`。MIMO 内核每个线程在寄存器中同时累加 Q 个输出块，使 H 的读取按 Q 复用。
  - taps → H：GPU 分块 FFT 生成半谱，峰值工作缓冲约 32MiB（`Q=8, P=32768` 为 64MiB），不把 640MB 原始 taps 常驻 GPU。
  - 主机侧 pinned staging 上传输入窗口、下载因果输出块；零相位看前偏移与时间线编号在主机侧显式切片。
- **离线验证器**与 **基准**：`selftest`、`verify-full`（独立 CPU float64 全规模 oracle）、`bench`、`plan`。

## 未实现／未验证

- mpv 的上游 lookahead 音频节点、暂停／seek／flush／generation 控制、EOF 状态机；
- 异步多槽提交、AO 实时拉取、PTP/AES67、`out_time_ns` 记账；
- 可用的 CPU SIMD 回退；本原型的 CPU FDL 只用 double 做数值基准；
- Vulkan validation layer、设备丢失恢复、GPU 时间戳、多厂商验证、与视频并发负载；
- 生产级资源池／子分配；H 是单个 1.3GB 分配，当前 AMD 设备满足其 2GB `maxMemoryAllocationSize`，其他设备需要检查。

## 环境与构建

- Windows x64，.NET 10 SDK（本机 10.0.301）。
- Vulkan 1.1 计算设备。实测设备：AMD Radeon 780M Graphics（Ryzen 7 7840HS 核显，驱动 26.12.1，Vulkan 1.4.367）。
- NuGet 包：`Vortice.Vulkan` 3.4.0（仅工具项目引用，产品解决方案不引用）。
- SPIR-V 已预编译在 `Shaders/spv/`，普通构建不需要 DXC：

```powershell
dotnet build -c Release tools/Aes67MimoReference/Aes67MimoReference.csproj
```

重新生成 SPIR-V（可选）：本机 Windows SDK 自带的 DXC 没有 SPIR-V codegen，需要官方带 SPIR-V 支持的 DXC（本实现使用 v1.10.2611 的 `dxc_2026_11_26.zip`，x64）：

```powershell
$env:AES67_DXC = "C:\path\to\dxc-spirv\bin\x64\dxc.exe"
./tools/Aes67MimoReference/compile-shaders.ps1
```

## 命令

在仓库根目录：

```powershell
# 13 项数值、路径、Q 批处理、大 FFT 和 EOF 时间线测试
dotnet run -c Release --project tools/Aes67MimoReference -- selftest

# 精确打印首块起播预充、EOF 补零、主机环内存公式
dotnet run -c Release --project tools/Aes67MimoReference -- plan

# 全规模 160M taps：一个稳态块与独立 CPU float64 oracle 对比
dotnet run -c Release --project tools/Aes67MimoReference -- verify-full --p 4096 --q 8 --length 625001

# 全规模基准（160M taps，默认 P=4096,8192,32768 × Q=1,2,4,8）
dotnet run -c Release --project tools/Aes67MimoReference -- bench --length 625001 --batches 24 --warmup 4 --csv tools/Aes67MimoReference/results/bench-amd780m.csv
```

`bench` 每个被测批次包含：主机填充 pinned 输入窗口、记录并提交全部 GPU 内核、等待 fence、拷贝输出设备缓冲到 pinned、再拷贝到托管数组。稳态计时前排空 K 个历史块并做 warmup；计时不含预充。

## 文件

| 文件 | 作用 |
|---|---|
| `CpuDsp.cs` | float64 直接卷积、CPU FDL、时间线公式与切片 |
| `GpuFirEngine.cs` | Vulkan 引擎、H 初始化、Q 批处理、输入/输出 staging |
| `VulkanContext.cs` / `ComputeProgram.cs` | 最小 Vulkan 计算上下文、缓冲、描述符、管线 |
| `Shaders/*.hlsl` | FFT、输入打包、H/X 存储、MIMO、Y 解包、提取 |
| `SelfTests.cs` | 自测与测试夹具 |
| `FullScaleOracle.cs` | 独立 CPU float64 全规模单块 oracle |
| `Benchmark.cs` / `TimelinePlanner.cs` | 基准与时间线／缓冲计算 |
| `results/` | 本机实测的原始 CSV、验证日志、时间线输出 |

## 本机结果速览

- 13/13 自测通过；全量 160M taps 下 3 个 P 的独立 float64 对比通过。
- idle 桌面、AMD Radeon 780M：批次端到端中位吞吐 **3.8×–35.2× 实时**，采样最坏批次 **3.5×–33.9× 实时**。
- H 频谱 1224.3–1280.0MiB；引擎缓冲合计 1393.8–1562.0MiB；初始化 1.94–2.70s（含 CPU 端现场生成 1.6 亿 taps）。
- float32 vs float64：测试信号 RMS 为 -6.7~-6.8dBFS 时，绝对 RMS 误差 -124.7~-128.5dBFS，峰值误差 -112.7~-114.6dBFS。
- 主要设计问题见复核报告：EOF 零相位尾响应需要约 2D 补零而不能只补 D；全 Q 批量启动会额外增加预充（P=32768,Q=8 时首音要等 10.92s）；主机原始输入环的内存估算可显著降低；数值验收门槛必须先定义信号电平。
