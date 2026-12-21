struct TapParams {
    uint n;
    uint p;
    uint rows;
    uint pad;
};
[[vk::push_constant]] ConstantBuffer<TapParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float> taps;
[[vk::binding(1, 0)]] RWStructuredBuffer<float2> work;

[numthreads(256, 1, 1)]
void main(uint3 did : SV_DispatchThreadID) {
    uint k = did.x;
    uint row = did.y;
    if (k >= pc.n || row >= pc.rows) return;
    float v = (k < pc.p) ? taps[row * pc.p + k] : 0.0;
    work[row * pc.n + k] = float2(v, 0.0);
}

