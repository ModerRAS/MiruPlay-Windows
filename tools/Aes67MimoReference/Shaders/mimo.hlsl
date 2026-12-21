#ifndef QVAL
#define QVAL 1
#endif

struct MimoParams {
    uint bins;
    uint kCount;
    uint m0;
    uint xMask;
};
[[vk::push_constant]] ConstantBuffer<MimoParams> pc;
[[vk::binding(0, 0)]] StructuredBuffer<float2> hspec;
[[vk::binding(1, 0)]] StructuredBuffer<float2> xring;
[[vk::binding(2, 0)]] RWStructuredBuffer<float2> yspec;

// Threads (bin, output channel) map to contiguous H reads. Each thread
// accumulates QVAL consecutive output blocks so H is read only once per tile.
[numthreads(16, 16, 1)]
void main(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID) {
    uint b = gid.x * 16 + tid.x;
    uint o = tid.y;
    if (b >= pc.bins) return;

    float2 acc[QVAL];
    uint slots[QVAL];
    uint valid[QVAL];
    [unroll]
    for (int q = 0; q < QVAL; q++) {
        acc[q] = float2(0.0, 0.0);
        slots[q] = 0;
        valid[q] = 0;
    }

    for (uint r = 0; r < pc.kCount; r++) {
        [unroll]
        for (int q = 0; q < QVAL; q++) {
            int blk = (int)pc.m0 + q - (int)r;
            valid[q] = (blk >= 0) ? 1u : 0u;
            slots[q] = (blk >= 0) ? (((uint)blk) & pc.xMask) : 0u;
        }
        uint hBase = (r * 256 + o * 16) * pc.bins + b;
        [unroll]
        for (uint i = 0; i < 16; i++) {
            float2 hv = hspec[hBase + i * pc.bins];
            [unroll]
            for (int q = 0; q < QVAL; q++) {
                if (valid[q] != 0) {
                    float2 xv = xring[(slots[q] * 16 + i) * pc.bins + b];
                    acc[q].x += hv.x * xv.x - hv.y * xv.y;
                    acc[q].y += hv.x * xv.y + hv.y * xv.x;
                }
            }
        }
    }

    [unroll]
    for (int q = 0; q < QVAL; q++) {
        yspec[(q * 16 + o) * pc.bins + b] = acc[q];
    }
}

