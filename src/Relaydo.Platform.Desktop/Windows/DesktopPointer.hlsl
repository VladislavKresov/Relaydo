// DXGI can provide the pointer separately. Composite just its clipped rectangle
// in the native desktop resolution, including monochrome AND/XOR cursors.
Texture2D<float4> screen : register(t0);
Texture2D<float4> shape : register(t1);
cbuffer Pointer : register(b0) { int2 origin; uint masked; uint padding; };

float4 vertex(uint id : SV_VertexID) : SV_Position {
    return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0, 1);
}

float4 pixel(float4 p : SV_Position) : SV_Target {
    int2 xy = int2(p.xy);
    float4 color = shape.Load(int3(xy-origin, 0));
    if (masked == 0) return float4(lerp(screen.Load(int3(xy,0)).rgb, color.rgb, color.a),1);
    if (color.a == 0) return float4(color.rgb,1);
    uint3 under = (uint3)round(screen.Load(int3(xy,0)).rgb * 255);
    return float4((under ^ (uint3)round(color.rgb * 255)) / 255.0,1);
}
