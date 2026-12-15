#version 450

layout(location = 0) in vec4 vColor;
layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;      // @color @default = vec4(0.20, 0.88, 1.0, 0.86)
    vec4 _MainTex_ST; // @default = vec4(0.0, 0.0, 1.0, 1.0)
    vec4 _HoloParams; // @default = vec4(0.5, 0.0, 0.0, 1.0)  x=localProgress, y=timeSec, z=mode(0=build/reconstruct,1=repairOverlay), w=isWorking
    vec4 _TexelSize;  // @default = vec4(0.001953125, 0.001953125, 512.0, 512.0)
    vec4 _TileRect;   // @default = vec4(0.0, 0.0, 1.0, 1.0)  xy=uvOffset, zw=uvScale in mesh UV space (supports 8x8 oblique tile meshes)
} uMaterial;

layout(set = 2, binding = 1) uniform sampler2D _MainTex;

void main()
{
    // Sample directly using RimWorld's standard _MainTex_ST (with flipTextureST=true) so mesh UVs match Cutout 1:1
    vec2 uv = vUv * uMaterial._MainTex_ST.zw + uMaterial._MainTex_ST.xy;

    vec4 tex = texture(_MainTex, uv);
    if (tex.a < 0.08)
        discard;

    vec2 tileMin = uMaterial._TileRect.xy;
    vec2 tileSize = max(uMaterial._TileRect.zw, vec2(1e-5));
    vec2 uvA = tileMin * uMaterial._MainTex_ST.zw + uMaterial._MainTex_ST.xy;
    vec2 uvB = (tileMin + tileSize) * uMaterial._MainTex_ST.zw + uMaterial._MainTex_ST.xy;
    vec2 uvMin = min(uvA, uvB);
    vec2 uvMax = max(uvA, uvB);

    float progress = clamp(uMaterial._HoloParams.x, 0.0, 1.0);
    float timeSec = uMaterial._HoloParams.y;
    float mode = uMaterial._HoloParams.z;
    float isWorking = clamp(uMaterial._HoloParams.w, 0.0, 1.0);

    vec3 holoTint = uMaterial._Color.rgb * vColor.rgb;
    float masterAlpha = clamp(uMaterial._Color.a * vColor.a, 0.0, 1.0);

    // 4-tap alpha silhouette edge highlight clamped strictly inside the active tile rect
    vec2 stepUv = uMaterial._TexelSize.xy * 2.0;
    float aL = texture(_MainTex, clamp(uv + vec2(-stepUv.x, 0.0), uvMin, uvMax)).a;
    float aR = texture(_MainTex, clamp(uv + vec2( stepUv.x, 0.0), uvMin, uvMax)).a;
    float aD = texture(_MainTex, clamp(uv + vec2(0.0, -stepUv.y), uvMin, uvMax)).a;
    float aU = texture(_MainTex, clamp(uv + vec2(0.0,  stepUv.y), uvMin, uvMax)).a;
    float minNeighborA = min(min(aL, aR), min(aD, aU));
    float edgeMask = clamp((tex.a - minNeighborA) * 2.4, 0.0, 1.0);

    // Local tile vertical coordinate [0..1] (0=bottom, 1=top in OpenGL mesh UV space)
    float localY = clamp((vUv.y - tileMin.y) / tileSize.y, 0.0, 1.0);
    float luma = dot(tex.rgb, vec3(0.299, 0.587, 0.114));
    float scanWave = 0.5 + 0.5 * sin(localY * 135.0 - timeSec * (4.5 + 5.0 * isWorking));
    float flicker = 0.93 + 0.07 * sin(timeSec * 19.0 + localY * 11.0);

    if (mode > 0.5)
    {
        // Mode 1: Repair scan overlay on an existing intact-but-damaged bone
        float sweepPos = fract(timeSec * (0.45 + 0.35 * isWorking));
        float sweepDist = abs(localY - sweepPos);
        float sweepBand = exp(-sweepDist * 26.0);
        float pulse = 0.65 + 0.35 * sin(timeSec * 5.0);
        vec3 col = holoTint * (0.80 + 0.60 * sweepBand + 0.50 * edgeMask);
        float alpha = tex.a * masterAlpha * clamp(0.20 + 0.26 * edgeMask + 0.34 * sweepBand + 0.10 * scanWave, 0.0, 0.76) * pulse;
        outColor = vec4(col * alpha, alpha);
        if (outColor.a < 0.01)
            discard;
        return;
    }

    // Mode 0: Build / Missing-part reconstruction (hologram above progress, solid sprite below progress)
    float distFromFront = localY - progress;
    float laserBand = exp(-abs(distFromFront) * 38.0) * (0.75 + 0.35 * isWorking);

    if (distFromFront <= 0.0)
    {
        // Completed portion of this part: real sprite with weld-front afterglow
        float heatTrail = exp(distFromFront * 15.0) * (0.50 + 0.45 * isWorking);
        vec3 solidRgb = tex.rgb + holoTint * (heatTrail * 0.60 + laserBand * 1.05);
        float solidA = tex.a;
        outColor = vec4(solidRgb * solidA, solidA);
    }
    else
    {
        // Unbuilt portion of this part: bright cyan/amber blueprint hologram with scanlines & silhouette rim
        float holoBase = (0.48 + 0.62 * luma) * (0.78 + 0.22 * scanWave) * flicker;
        vec3 holoRgb = holoTint * (holoBase + edgeMask * 1.05 + laserBand * 1.35);
        float holoA = tex.a * masterAlpha * clamp(0.42 + 0.24 * luma + 0.38 * edgeMask + 0.16 * scanWave + laserBand * 0.60, 0.0, 0.96);
        outColor = vec4(holoRgb * holoA, holoA);
    }

    if (outColor.a < 0.01)
        discard;
}
