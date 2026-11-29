#version 330 core

uniform sampler2D inputTexture;
uniform sampler2D depthTexture;

in vec2 frameSize;
in vec2 texCoords[11];

out vec4 outColor;

// Optimum: derive all 11 bilateral taps from texCoords[5] (center) and
// texCoords[6] (center + 1 step) to stay link-compatible with vanilla
// bilateralblur.vsh while fixing vanilla's uninitialized texCoords[10],
// dropping the redundant center depth fetch, and accumulating scalar SSAO.
void main(void)
{
	vec2 center = texCoords[5];
	vec2 step = texCoords[6] - center;

	float refDepth = texture(depthTexture, center).r;
	float fac = 300.0;

	vec2 c0 = center - step * 5.0;
	vec2 c1 = center - step * 4.0;
	vec2 c2 = center - step * 3.0;
	vec2 c3 = center - step * 2.0;
	vec2 c4 = center - step;
	vec2 c6 = center + step;
	vec2 c7 = center + step * 2.0;
	vec2 c8 = center + step * 3.0;
	vec2 c9 = center + step * 4.0;
	vec2 c10 = center + step * 5.0;

	float w0 = (1.0 - clamp(abs(texture(depthTexture, c0).r - refDepth) * fac, 0.0, 1.0)) * 0.003456;
	float w1 = (1.0 - clamp(abs(texture(depthTexture, c1).r - refDepth) * fac, 0.0, 1.0)) * 0.015715;
	float w2 = (1.0 - clamp(abs(texture(depthTexture, c2).r - refDepth) * fac, 0.0, 1.0)) * 0.051008;
	float w3 = (1.0 - clamp(abs(texture(depthTexture, c3).r - refDepth) * fac, 0.0, 1.0)) * 0.118235;
	float w4 = (1.0 - clamp(abs(texture(depthTexture, c4).r - refDepth) * fac, 0.0, 1.0)) * 0.195779;
	float w5 = 0.231613;
	float w6 = (1.0 - clamp(abs(texture(depthTexture, c6).r - refDepth) * fac, 0.0, 1.0)) * 0.195779;
	float w7 = (1.0 - clamp(abs(texture(depthTexture, c7).r - refDepth) * fac, 0.0, 1.0)) * 0.118235;
	float w8 = (1.0 - clamp(abs(texture(depthTexture, c8).r - refDepth) * fac, 0.0, 1.0)) * 0.051008;
	float w9 = (1.0 - clamp(abs(texture(depthTexture, c9).r - refDepth) * fac, 0.0, 1.0)) * 0.015715;
	float w10 = (1.0 - clamp(abs(texture(depthTexture, c10).r - refDepth) * fac, 0.0, 1.0)) * 0.003456;

	float wsum = w0 + w1 + w2 + w3 + w4 + w5 + w6 + w7 + w8 + w9 + w10;

	float acc = texture(inputTexture, center).r * w5;
	acc += texture(inputTexture, c0).r * w0;
	acc += texture(inputTexture, c1).r * w1;
	acc += texture(inputTexture, c2).r * w2;
	acc += texture(inputTexture, c3).r * w3;
	acc += texture(inputTexture, c4).r * w4;
	acc += texture(inputTexture, c6).r * w6;
	acc += texture(inputTexture, c7).r * w7;
	acc += texture(inputTexture, c8).r * w8;
	acc += texture(inputTexture, c9).r * w9;
	acc += texture(inputTexture, c10).r * w10;

	float occ = acc / wsum;
	outColor = vec4(occ, occ, occ, 1.0);
}
