struct PackParams {
    uint n;
    uint p;
    uint q;
    uint pad;
};
[[vk::push_constant]] ConstantBuffer<PackParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float> pcmIn;
[[vk::binding(1, 0)]] RWStructuredBuffer<float2> work;

[numthreads(256, 1, 1)]
void main(uint3 did : SV_DispatchThreadID) {
    uint k = did.x;
    uint row = did.y;
    if (k >= pc.n || row >= pc.q * 16) return;
    uint q = row / 16;
    uint ch = row % 16;
    uint span = (pc.q + 1) * pc.p;
    uint offset = ch * span + q * pc.p + k;
    work[row * pc.n + k] = float2(pcmIn[offset], 0.0);
}

