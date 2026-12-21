struct FftParams {
    uint n;
    uint rows;
    uint inverse;
    uint pad;
};

[[vk::push_constant]] ConstantBuffer<FftParams> pc;
[[vk::binding(0, 0)]] RWStructuredBuffer<float2> data;

static const float PI = 3.14159265358979323846;

float2 cmul(float2 a, float2 b) {
    return float2(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
}

// One workgroup owns one row. All butterflies of a stage are separated by a
// device-scope memory barrier so every thread sees the other threads writes.
[numthreads(256, 1, 1)]
void main(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID) {
    uint row = gid.x;
    uint n = pc.n;
    if (row >= pc.rows) return;
    uint base = row * n;
    uint logN = firstbithigh(n);

    // In-place bit-reversal permutation.
    for (uint i = tid.x; i < n; i += 256) {
        uint j = reversebits(i) >> (32 - logN);
        if (j > i) {
            float2 ti = data[base + i];
            float2 tj = data[base + j];
            data[base + i] = tj;
            data[base + j] = ti;
        }
    }
    DeviceMemoryBarrierWithGroupSync();

    uint halfCount = n >> 1;
    for (uint len = 2; len <= n; len <<= 1) {
        uint half = len >> 1;
        for (uint t = tid.x; t < halfCount; t += 256) {
            uint pos = t & (half - 1);
            uint i0 = 2 * t - pos;
            uint i1 = i0 + half;
            float angle = (pc.inverse != 0 ? 2.0 : -2.0) * PI * (float)pos / (float)len;
            float2 w = float2(cos(angle), sin(angle));
            float2 u = data[base + i0];
            float2 v = cmul(data[base + i1], w);
            data[base + i0] = u + v;
            data[base + i1] = u - v;
        }
        DeviceMemoryBarrierWithGroupSync();
    }

    if (pc.inverse != 0) {
        float invN = 1.0 / (float)n;
        for (uint k = tid.x; k < n; k += 256) {
            data[base + k] *= invN;
        }
    }
}

