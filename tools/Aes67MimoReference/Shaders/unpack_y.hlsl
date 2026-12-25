struct UnpackParams {
    uint n;
    uint p;
    uint q;
    uint bins;
    uint pad0;
    uint pad1;
};
[[vk::push_constant]] ConstantBuffer<UnpackParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float2> yspec;
[[vk::binding(1, 0)]] RWStructuredBuffer<float2> work;

[numthreads(256, 1, 1)]
void main(uint3 did : SV_DispatchThreadID) {
    uint k = did.x;
    uint row = did.y;
    if (k >= pc.n || row >= pc.q * 16) return;
    float2 v;
    if (k <= pc.p) {
        v = yspec[row * pc.bins + k];
    } else {
        float2 t = yspec[row * pc.bins + (pc.n - k)];
        v = float2(t.x, -t.y);
    }
    work[row * pc.n + k] = v;
}

