struct ExtractParams {
    uint n;
    uint p;
    uint q;
    uint pad;
};
[[vk::push_constant]] ConstantBuffer<ExtractParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float2> work;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> pcmOut;

[numthreads(256, 1, 1)]
void main(uint3 did : SV_DispatchThreadID) {
    uint k = did.x;
    uint row = did.y;
    if (k >= pc.p || row >= pc.q * 16) return;
    pcmOut[row * pc.p + k] = work[row * pc.n + pc.p + k].x;
}

