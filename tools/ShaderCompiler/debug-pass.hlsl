sampler2D input : register(s0);
float4 main(float2 uv : TEXCOORD0) : COLOR { return float4(tex2D(input, uv).rgb, 1.0); }
