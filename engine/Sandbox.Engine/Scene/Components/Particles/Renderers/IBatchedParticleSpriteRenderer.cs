using Sandbox.Rendering;
using System.Runtime.InteropServices;
using static Sandbox.ParticleSpriteRenderer;
using static Sandbox.Rendering.SpriteBatchSceneObject;

namespace Sandbox;

/// <summary>
/// Interface for batched particle renderers that can be processed by SceneSpriteSystem
/// </summary>
internal interface IBatchedParticleSpriteRenderer : ISpriteRenderGroup
{
	internal enum ParticleType
	{
		Sprite,
		Text
	}

	ParticleType Type => ParticleType.Sprite;
	ParticleEffect ParticleEffect { get; }
	float Scale { get; }
	Vector3 WorldScale { get; }
	Rotation WorldRotation { get; }
	bool FaceVelocity { get; }
	bool VelocityStretch => false;
	ParticleFloat StretchTime => 0;
	Vector2 StretchLengthLimits => new( 0, 2000 );
	float StretchFadeIn => 0;
	float RotationOffset { get; }
	bool MotionBlur { get; }
	bool LeadingTrail { get; }
	float BlurAmount { get; }
	float BlurSpacing { get; }
	float BlurOpacity { get; }
	bool Lighting { get; }
	Vector2 Pivot { get; }
	float DepthFeather { get; }
	float CameraFadeNear { get; }
	float CameraFadeFar { get; }
	RangedFloat ApparentSizeFade => default;
	float FogStrength { get; }
	FilterMode TextureFilter { get; }

	// Implemented by derived classes
	Texture RenderTexture { get; }

	/// <summary>
	/// Normal map used for scene-color refraction, or null for ordinary sprites and text.
	/// </summary>
	Texture RefractionNormalTexture => null;

	/// <summary>
	/// Refraction offset in render pixels. Renderers opt in by supplying their own strength.
	/// </summary>
	ParticleFloat RefractionStrength => 0.0f;

	/// <summary>A text block in this frame's glyph buffers, for text renderers. Default when there's nothing to draw.</summary>
	GpuFontText.Placement TextSprite => default;

	// Additional properties needed for some renderers
	BillboardAlignment Alignment { get; }

	/// <summary>
	/// Result of particle processing operation
	/// </summary>
	internal readonly record struct ParticleProcessResult( int SpriteCount, int SplotCount, BBox Bounds );

	/// <summary>
	/// Efficiently converts particle data directly into GPU-ready SpriteData format.
	/// This is the hot path for particle rendering - bypasses intermediate allocations
	/// by writing directly to the destination sprite buffer.
	/// </summary>
	internal unsafe ParticleProcessResult ProcessParticlesDirectly( Span<SpriteData> destinationBuffer )
	{
		SamplerState sampler = new() { AddressModeU = TextureAddressMode.Clamp, AddressModeV = TextureAddressMode.Clamp };

		var particles = CollectionsMarshal.AsSpan( ParticleEffect.Particles );
		var count = particles.Length;

		if ( count == 0 || destinationBuffer.Length < count )
			return new( 0, 0, default );

		// Get texture from the renderer-specific implementation, or the text block drawn from its outlines
		var texture = RenderTexture ?? Texture.White;
		var textSprite = TextSprite;
		bool isText = Type == ParticleType.Text;
		if ( isText && textSprite.Width == 0 )
			return new( 0, 0, default );

		// Precompute constants
		var scale = MathF.Abs( (Scale / 2f) * WorldScale.x );
		var objectAngles = WorldRotation;
		var billboardModeUint = (uint)(SpriteRenderer.BillboardMode)Alignment;
		var isObjectAlignment = Alignment == BillboardAlignment.Object;
		var needVelocityAlignmentFix = Alignment == BillboardAlignment.LookAtCamera || Alignment == BillboardAlignment.RotateToCamera;

		var blurAmountRemapped = BlurAmount.Remap( 0, 1, 0, 6, false );
		var blurSpacingRemapped = BlurSpacing.Remap( 0, 1, 0, 1, false );
		var leadingTrailMultiplier = LeadingTrail ? 2f : 1f;
		var velocityStretch = VelocityStretch;
		var stretchTime = StretchTime;
		var stretchLimits = StretchLengthLimits;
		var stretchFadeIn = StretchFadeIn;
		var rotationOffsetValue = FaceVelocity && !velocityStretch ? RotationOffset : -1.0f;

		var samplerIndex = SamplerState.GetBindlessIndex( sampler with { Filter = TextureFilter } );
		var sequenceData = texture.SequenceData;
		var lightingValue = Lighting ? 1 : 0;
		var textureHandle = texture?.Index ?? Texture.Invalid.Index;
		var normalTextureHandle = RefractionNormalTexture?.Index ?? 0;
		var refractionStrength = RefractionStrength;

		var motionBlurEnabled = MotionBlur && !velocityStretch;
		const float blurReciprocal = 0.02f;

		var packedFogAndAlpha = SpriteData.PackFogAndAlphaCutout( this.FogStrength, 0.001f );
		var depthFeather = Opaque && !Additive ? 0f : DepthFeather;
		var packedCameraFade = SpriteData.PackFadeRange( CameraFadeNear, CameraFadeFar );
		var sizeFade = ApparentSizeFade;
		var packedSizeFade = sizeFade.Max > sizeFade.Min && !Opaque ? SpriteData.PackFadeRange( sizeFade.Min, sizeFade.Max ) : 0u;
		var blurOpacity = BlurOpacity;
		var origin = Pivot;
		var renderFlags = SpriteFlags.None;
		if ( ParticleEffect.SnapToFrame ) renderFlags |= SpriteFlags.SnapToFrame;
		if ( isText ) renderFlags |= SpriteFlags.Text;
		if ( velocityStretch ) renderFlags |= SpriteFlags.VelocityStretch;

		// A text sprite carries its block's placement where a sprite carries its texture, see sprite_ps.shader
		var size = isText ? new Vector2( textSprite.Width, textSprite.Height ) : texture.Size;
		var aspect = size.x / size.y;
		if ( isText )
		{
			textureHandle = textSprite.InstanceOffset;
			samplerIndex = textSprite.TileOffset;
		}
		float textSize = BitConverter.Int32BitsToSingle( (int)size.x | ((int)size.y << 16) );

		int validCount = 0;
		int totalSplotCount = 0;
		var boundsMin = new Vector3( float.MaxValue, float.MaxValue, float.MaxValue );
		var boundsMax = new Vector3( float.MinValue, float.MinValue, float.MinValue );
		var pivotMaxX = MathF.Max( origin.x, 1f - origin.x );
		var pivotMaxY = MathF.Max( origin.y, 1f - origin.y );

		fixed ( SpriteData* destinationPtr = destinationBuffer )
		{
			for ( int index = 0; index < count; index++ )
			{
				ref var p = ref particles[index];

				ref readonly var pos = ref p.Position;
				ref readonly var vel = ref p.Velocity;

				var angles = p.Angles;
				if ( isObjectAlignment )
				{
					var newRotation = (objectAngles * angles.ToRotation()).Angles();
					angles.pitch = newRotation.pitch;
					angles.yaw = newRotation.yaw;
					angles.roll = newRotation.roll;
				}

				float sequenceTime = p.SequenceTime.y + p.SequenceTime.z;
				if ( p.SequenceTime.x > 0f )
					sequenceTime += p.SequenceTime.x;

				int splots = 0;
				if ( motionBlurEnabled )
				{
					float speed = vel.Length * blurAmountRemapped;
					splots = Math.Clamp( (int)(speed * blurReciprocal), 0, 8 );
				}

				// Accumulate total splot count for precomputation optimization
				totalSplotCount += splots * (int)leadingTrailMultiplier;

				var scaleX = p.Size.x * scale;
				var scaleY = p.Size.y * scale;

				if ( isText || (sequenceData == Vector4.Zero && aspect != 1) )
				{
					scaleX *= aspect;
				}

				var particlePos = new Vector3( pos.x, pos.y, pos.z );
				if ( velocityStretch )
				{
					var length = vel.Length * MathF.Max( 0, stretchTime.Evaluate( p, 7193 ) );
					if ( stretchFadeIn > 0 ) length *= Math.Clamp( p.Age / stretchFadeIn, 0, 1 );
					if ( length <= 0 ) continue;
					length = Math.Clamp( length, MathF.Max( 0, stretchLimits.x ), MathF.Max( 0, MathF.Max( stretchLimits.x, stretchLimits.y ) ) );
					length *= scale * 2;
					scaleY = length * 0.5f;
					scaleX = MathF.Min( scaleX, scaleY );
					particlePos -= vel.Normal * scaleY;
				}

				float halfSize = MathF.Max( pivotMaxX * 2f * scaleX, pivotMaxY * 2f * scaleY );
				var expand = new Vector3( halfSize, halfSize, halfSize );
				boundsMin = Vector3.Min( boundsMin, particlePos - expand );
				boundsMax = Vector3.Max( boundsMax, particlePos + expand );

				var rgbe = p.Color.ToRgbe();
				var alpha = (byte)((p.Color.a * p.Alpha).Clamp( 0.0f, 1.0f ) * 255.0f);
				var tintColor = new Color32( rgbe.r, rgbe.g, rgbe.b, alpha );

				var overlayRgbe = p.OverlayColor.ToRgbe();
				var overlayAlpha = (byte)(p.OverlayColor.a.Clamp( 0.0f, 1.0f ) * 255.0f);
				var overlayColor = new Color32( overlayRgbe.r, overlayRgbe.g, overlayRgbe.b, overlayAlpha );

				// we are packing the exponent in the second half of the lighting flag
				uint packedExponent = (uint)((byte)lightingValue | rgbe.a << 16);

				var velocity = vel;
				if ( needVelocityAlignmentFix )
				{
					// Keep the last orientation when the particle stops moving, matches the shader's velocity threshold
					if ( velocity.LengthSquared > 0.001f )
						p.LastVelocity = velocity;
					else
						velocity = p.LastVelocity;
				}

				var spritePtr = destinationPtr + validCount;

				spritePtr->Position = particlePos;
				spritePtr->Rotation = new Vector3( angles.pitch, angles.yaw, angles.roll );
				spritePtr->Scale = new Vector2( scaleX, scaleY );
				spritePtr->Velocity = velocity;
				spritePtr->MotionBlur = new Vector4( leadingTrailMultiplier, blurAmountRemapped, blurSpacingRemapped, blurOpacity );
				spritePtr->TextureHandle = textureHandle;
				spritePtr->TintColor = tintColor.RawInt;
				spritePtr->OverlayColor = overlayColor.RawInt;
				spritePtr->RenderFlags = (int)renderFlags;
				spritePtr->BillboardMode = billboardModeUint;
				spritePtr->FogStrengthCutout = packedFogAndAlpha;
				spritePtr->Lighting = packedExponent;
				spritePtr->DepthFeather = depthFeather;
				spritePtr->CameraFade = packedCameraFade;
				spritePtr->SizeFade = packedSizeFade;
				spritePtr->NormalTextureHandle = normalTextureHandle;
				spritePtr->RefractionStrength = MathF.Max( refractionStrength.Evaluate( p, 6271 ), 0.0f );
				spritePtr->SamplerIndex = samplerIndex;
				spritePtr->Splots = splots;
				spritePtr->RotationOffset = rotationOffsetValue;
				spritePtr->Sequence = isText ? textSprite.TilesX : p.Sequence & 255;
				spritePtr->SequenceTime = isText ? textSize : sequenceTime;
				spritePtr->BlendSheetUV = sequenceData;
				spritePtr->Offset = origin;

				validCount++;
			}
		}

		return new( validCount, totalSplotCount, validCount == 0 ? default : new BBox( boundsMin, boundsMax ) );
	}
}
