// The sandbox HUD composited over the frame (HudCanvas): the HUD texture's straight colour, its HDR glow, scanlines, faded by the HUD opacity.

import sbox.pass.v1;

// HUD
[Attribute( "HudTexture" )] Texture2D Hud;
[Attribute( "HudInvSize" )] float2 HudInvSize;
[Attribute( "HudOffset" )] float2 HudOffset; // from the screen to where this area is in the HUD texture, in pixels

// frame buffer
[Engine( EngineResource.FrameBufferCopy ), Srgb] Texture2D Frame;
[Attribute( "FrameBufferCopyRectangle" )] float4 FrameRect = float4( 0.0, 0.0, 1.0, 1.0 );

// glow settings
[Attribute( "GlowTexture" )] Texture2D Glow;
float GlowStrength = 0.22; // how fast HDR excess turns into glow
float ScanlineIntensity = 0.46;
float ScanlinePeriod; // screen pixels from one line to the next, set by HudCanvas
float ScanlineThickness = 0.55; // share of the period that is dark
float ScanlineSoftness = 0.04; // edge blur, as a share of the period
float HudOpacity = 1.0; // the player's HUD opacity, fades the HUD and its glow together

// HUD target is gamma encoded and premultiplied, returns the straight clamped gamma colour and the coverage
float4 SampleHud( float2 uv )
{
	float4 s = Hud.SampleLevel( g_sTrilinearBorder, uv, 0 );
	return s.a > 0.00001 ? float4( saturate( s.rgb / s.a ), saturate( s.a ) ) : 0;
}

float3 GlowAt( float2 uv )
{
	float3 vExcess = Glow.SampleLevel( g_sTrilinearClamp, uv, 0 ).rgb;
	return 1.0 - exp( -vExcess * GlowStrength );
}

float ScanlineMask( float flPixelY )
{
	float t = frac( flPixelY / ScanlinePeriod );
	float flHalf = ScanlineThickness * 0.5;
	return 1.0 - smoothstep( flHalf - ScanlineSoftness, flHalf + ScanlineSoftness, abs( t - 0.5 ) );
}

[TwoSided, NoDepthWrite, ShaderFlag( "bWantsFBCopyTexture" )]
[shader( "pixel" )]
float4 MainPs( UiInput i ) : SV_Target0
{
	float2 vPixel = i.vPositionPs.xy;
	float2 vHudUv = ( vPixel + HudOffset ) * HudInvSize;

	float2 vNdc = i.vPositionSs.xy / i.vPositionSs.w;
	float2 vFrameUv = ( float2( vNdc.x, -vNdc.y ) * 0.5 + 0.5 ) * FrameRect.zw;
	float3 vBackdrop = saturate( Frame.SampleLevel( g_sTrilinearClamp, vFrameUv, 0 ).rgb );
	if ( g_bUIFrameGrabEncoded && !g_bUIInPanelLayer )
		vBackdrop = SrgbGammaToLinear( vBackdrop );

	// additive glow onto the frame, in linear space
	float3 vGlow = GlowAt( vHudUv ) * HudOpacity;
	float3 vLinear = saturate( vBackdrop + vGlow );

	// HUD
	float4 vHud = SampleHud( vHudUv );
	vHud.a *= HudOpacity;
	float3 vHudLinear = 0;
	if ( vHud.a > 0 )
	{
		// blended in gamma space like the rest of the UI
		vLinear = SrgbGammaToLinear( lerp( SrgbLinearToGamma( vLinear ), vHud.rgb, vHud.a ) );
		vHudLinear = SrgbGammaToLinear( vHud.rgb );
	}

	// scanlines
	vLinear += ScanlineMask( vPixel.y ) * saturate( ScanlineIntensity ) * ( vHudLinear * vHud.a + vGlow );

	return UIEncodeOutput( float4( saturate( vLinear ), 1.0 ) );
}
