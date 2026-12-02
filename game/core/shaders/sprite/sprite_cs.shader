// sprite_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Compute vertices for sprite rendering";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/shared.slangh"

	float4 UnpackColor(uint packedColor)
	{
		float4 color;
		color.r = ((packedColor      ) & 0xFF) / 255.0f;
		color.g = ((packedColor >>  8) & 0xFF) / 255.0f;
		color.b = ((packedColor >> 16) & 0xFF) / 255.0f;
		color.a = ((packedColor >> 24) & 0xFF) / 255.0f;
		return color;
	}

	uint PackColor(float4 color)
	{
		uint r = (uint)(color.r * 255.0f);
		uint g = (uint)(color.g * 255.0f);
		uint b = (uint)(color.b * 255.0f);
		uint a = (uint)(color.a * 255.0f);
		return (r | (g << 8) | (b << 16) | (a << 24));
	}

	struct SpriteData 
	{
		float3 Position;
		float3 Rotation;
		float2 Scale;
		uint TintColor; 
		uint OverlayColor; 
		int TextureHandle;
		int RenderFlags;
		uint BillboardMode;
		uint FogStrengthCutout;
		uint Lighting;
		float DepthFeather;
		int SamplerIndex;
		int Splots;
		int Sequence;
		float SequenceTime;
		float RotationOffset;
		float4 MotionBlur;
		float3 Velocity;
		float4 BlendSheetUV;
		float2 Offset;
		uint CameraFade;
		int NormalTextureHandle;
		float RefractionStrength;
		uint SizeFade;
	};
	StructuredBuffer<SpriteData> SpriteBuffer < Attribute( "Sprites" ); >;
	RWStructuredBuffer<SpriteData> SpriteBufferOut < Attribute( "SpriteBufferOut" ); >;

	RWStructuredBuffer<float> DistanceBuffer < Attribute( "DistanceBuffer" ); >;
	float3 CameraPosition < Attribute ("CameraPosition"); >;

	int SpriteCount < Attribute( "SpriteCount"); >;
	RWStructuredBuffer<int> AtomicCounter < Attribute( "AtomicCounter" ); >;

	float4 g_MotionBlur < Attribute( "g_MotionBlur" ); >;
	
#define FLT_MAX 3.402823466e+38f

	groupshared int groupWriteSize[64];
    groupshared int groupWriteOffset[64];
    groupshared int groupBaseOffset;

	// Sort perspective sprites by squared distance and orthographic sprites by view-axis depth.
	float CalculateDistance(float3 worldPosition)
	{
		float3 delta = (worldPosition - CameraPosition);

		if ( g_matViewToProjection[3].w != 0.0f )
		{
			return dot( delta, g_vCameraDirWs.xyz );
		}

		return dot(delta, delta);
	}

	[numthreads( 64, 1, 1 ) ]
	[shader( "compute" )] void MainCs( uint2 dispatchId : SV_DispatchThreadID, uint3 GTid : SV_GroupThreadID )
	{
		uint i = dispatchId.x; 

		bool isValid = i < SpriteCount;

		// The last group can be partial. The device does not guarantee robust buffer access.
		uint spriteCapacity, distanceCapacity, outCapacity, stride;
		SpriteBuffer.GetDimensions( spriteCapacity, stride );
		DistanceBuffer.GetDimensions( distanceCapacity, stride );
		SpriteBufferOut.GetDimensions( outCapacity, stride );

		SpriteData sprite = (SpriteData)0;
		if ( i < spriteCapacity ) sprite = SpriteBuffer[i];
		float3 cameraAxis = g_vCameraDirWs;
		float3 cameraUp = g_vCameraUpDirWs;

		if(isValid)
		{
			if ( sprite.RotationOffset > -1 )
			{	
				float4 ss = mul( g_matWorldToView, float4( sprite.Velocity, 0 ) );
				ss.z = 0;
				ss = normalize( ss );
				sprite.Rotation.z += ToDegrees * atan2( ss.x, ss.y ) + sprite.RotationOffset;
			}

			if ( i < distanceCapacity ) DistanceBuffer[i] = CalculateDistance(sprite.Position);
			if ( i < outCapacity ) SpriteBufferOut[i] = sprite;
		}
		else if ( i < distanceCapacity )
		{
			DistanceBuffer[i] = FLT_MAX;
		}

		int writeSize = 0;
		int splotCount = 0;
		int leading = 1;

		groupWriteSize[GTid.x] = 0;

		if(isValid)
		{
			splotCount = sprite.Splots;

			leading = sprite.MotionBlur.r > 1 ? 2 : 1;
			writeSize = splotCount * leading;
		}

		groupWriteSize[GTid.x] = writeSize;

		GroupMemoryBarrierWithGroupSync();
		
		if (GTid.x == 0)
		{
			groupWriteOffset[0] = 0;

			for (uint j = 1; j < 64; ++j)
			{
				groupWriteOffset[j] = groupWriteOffset[j - 1] + groupWriteSize[j - 1];
			}
			
			// Reserve output space once per group.
			int totalGroupSize = groupWriteOffset[63] + groupWriteSize[63];
			InterlockedAdd(AtomicCounter[0], totalGroupSize, groupBaseOffset);
		}
		
		GroupMemoryBarrierWithGroupSync();

		if ( isValid && splotCount > 0 )
		{
			float4 tintColor = UnpackColor(sprite.TintColor);
			float4 overlayColor = UnpackColor(sprite.OverlayColor);

			if(overlayColor.a > 0.0)
			{
				tintColor.rgb = lerp( tintColor.rgb, overlayColor.rgb, overlayColor.a );
			}
			tintColor.a *= sprite.MotionBlur.a;

			float3 velocity = sprite.Velocity;
			float3 scale = velocity * (sprite.MotionBlur.z * 0.002f);

			int index = 0;
			int writeOffset = SpriteCount + groupBaseOffset + groupWriteOffset[GTid.x];
			for ( int f = 0; f < splotCount; f++ )
			{
				tintColor.a *= sprite.MotionBlur.a;
				tintColor.a = clamp( tintColor.a, 0.001, 1 );

				uint writeLocation = writeOffset + index;

				float3 moveStep = scale * f;

				// Leading trail
				SpriteData b = sprite;
				b.TintColor = PackColor(tintColor);

				float3 spritePosition = b.Position;
				if ( leading > 1 )
				{
					float3 pos = spritePosition;
					pos += moveStep;

					b.Position = pos;
					if ( writeLocation < distanceCapacity ) DistanceBuffer[writeLocation] = CalculateDistance(b.Position);
					if ( writeLocation < outCapacity ) SpriteBufferOut[writeLocation] = b;

					index++;
				}

				spritePosition -= moveStep;
				b.Position = spritePosition;

				writeLocation = writeOffset + index;
				if ( writeLocation < distanceCapacity ) DistanceBuffer[writeLocation] = CalculateDistance(b.Position);

				if ( writeLocation < outCapacity ) SpriteBufferOut[writeLocation] = b;

				index++;
			}
		}
	}

