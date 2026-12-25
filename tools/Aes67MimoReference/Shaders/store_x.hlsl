struct StoreXParams {
    uint n;
    uint bins;
    uint q;
    uint m0;
    uint xMask;
    uint pad;
};
[[vk::push_constant]] ConstantBuffer<StoreXParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float2> work;
[[vk::binding(1, 0)]] RWStructuredBuffer<float2> xring;

[numthreads(256, 1, 1)]
void main(uint3 did : SV_DispatchThreadID) {
    uint b = did.x;
    uint row = did.y;
    if (b >= pc.bins || row >= pc.q * 16) return;
    uint q = row / 16;
    uint ch = row % 16;
    uint block = pc.m0 + q;
    uint slot = block & pc.xMask;
    xring[(slot * 16 + ch) * pc.bins + b] = work[row * pc.n + b];
}

