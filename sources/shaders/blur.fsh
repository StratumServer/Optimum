#version 330 core

uniform sampler2D inputTexture;

in vec2 frameSize;
in vec2 texCoords[21];

out vec4 outColor;

// Optimum: 9-tap hardware-bilinear Gaussian equivalent to vanilla's 17-tap kernel
// (weights paired for GL_LINEAR FBOs), derived from texCoords[8] (center) and
// texCoords[9] (center + 1 step) to stay link-compatible with vanilla blur.vsh
// while fixing vanilla's uninitialized texCoords[16] and trimming unused varyings.
void main(void)
{
	vec2 center = texCoords[8];
	vec2 step = texCoords[9] - center;

	vec4 out_colour = texture(inputTexture, center) * 0.152663;
	vec2 o1 = step * 1.445425;
	vec2 o2 = step * 3.374857;
	vec2 o3 = step * 5.309234;
	vec2 o4 = step * 7.250484;

	out_colour += (texture(inputTexture, center + o1) + texture(inputTexture, center - o1)) * 0.255886;
	out_colour += (texture(inputTexture, center + o2) + texture(inputTexture, center - o2)) * 0.126531;
	out_colour += (texture(inputTexture, center + o3) + texture(inputTexture, center - o3)) * 0.035575;
	out_colour += (texture(inputTexture, center + o4) + texture(inputTexture, center - o4)) * 0.005677;

	outColor = out_colour;
}
