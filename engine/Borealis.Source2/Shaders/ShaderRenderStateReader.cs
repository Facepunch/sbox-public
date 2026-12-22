using Borealis.Shaders;
using Borealis.Source2.Resources;

namespace Borealis.Source2.Shaders;

internal static class ShaderRenderStateReader
{
	internal static ShaderRenderState Read( ByteReader reader )
	{
		var dynamicRasterizer = reader.Bool();
		var dynamicDepthStencil = reader.Bool();
		var dynamicBlend = reader.Bool();

		RasterizerDesc? rasterizer = null;
		if ( !dynamicRasterizer )
		{
			rasterizer = new RasterizerDesc
			{
				FillMode = reader.Byte(),
				CullMode = reader.Byte(),
				DepthClip = reader.Bool(),
				Multisample = reader.Bool(),
				DepthBias = reader.Int(),
				DepthBiasClamp = reader.Float(),
				SlopeScaledDepthBias = reader.Float(),
			};
		}

		DepthStencilDesc? depthStencil = null;
		if ( !dynamicDepthStencil )
		{
			var desc = new DepthStencilDesc
			{
				DepthTest = reader.Bool(),
				DepthWrite = reader.Bool(),
				DepthFunc = reader.Byte(),
			};

			var version = reader.Byte();
			reader.Byte();
			desc.StencilEnable = reader.Bool();
			desc.StencilReadMask = reader.Byte();
			desc.StencilWriteMask = reader.Byte();
			desc.FrontFail = reader.Byte();
			desc.FrontDepthFail = reader.Byte();
			desc.FrontPass = reader.Byte();
			desc.FrontFunc = reader.Byte();
			desc.BackFail = reader.Byte();
			desc.BackDepthFail = reader.Byte();
			desc.BackPass = reader.Byte();
			desc.BackFunc = reader.Byte();
			reader.Skip( 4 );

			// Shaders from before reverse-Z had their depth comparison flipped on load
			if ( version < 1 ) desc.DepthFunc = DepthStencilDesc.Reverse( desc.DepthFunc );
			depthStencil = desc;
		}

		BlendDesc blend = null;
		if ( !dynamicBlend )
		{
			blend = new BlendDesc { AlphaToCoverage = reader.Bool(), Independent = reader.Bool() };
			reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].Enable = reader.Bool();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].Source = reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].Destination = reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].Op = reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].SourceAlpha = reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].DestinationAlpha = reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].OpAlpha = reader.Byte();
			for ( int i = 0; i < 8; i++ ) blend.Targets[i].WriteMask = reader.Byte();
			reader.Skip( 8 );
		}

		return new ShaderRenderState { Rasterizer = rasterizer, DepthStencil = depthStencil, Blend = blend };
	}
}
