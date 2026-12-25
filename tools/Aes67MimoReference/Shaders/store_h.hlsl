struct StoreHParams {
    uint n;
    uint bins;
    uint kCount;
    uint paths;
    uint rowStart;
    uint rowCount;
};
[[vk::push_constant]] ConstantBuffer<StoreHParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float2> work;
[[vk::binding(1, 0)]] RWStructuredBuffer<float2> hspec;

[numthreads(256, 1, 1)]
void main(uint3 did : SV_DispatchThreadID) {
    uint b = did.x;
    uint j = did.y;
    if (b >= pc.bins || j >= pc.rowCount) return;
    uint globalRow = pc.rowStart + j;
    uint path = globalRow / pc.kCount;
    uint r = globalRow % pc.kCount;
    // Physical layout [r][o][i][bin] = [r][path][bin].
    uint dst = (r * pc.paths + path) * pc.bins + b;
    hspec[dst] = work[j * pc.n + b];
}

