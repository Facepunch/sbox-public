using NativeEngine;
using Sandbox.Rendering;
using System;

namespace EngineTests;

[TestClass]
public class RenderAttributeEnginePointerTests
{
	// Stands in for a real buffer, the handle is only stored and compared
	sealed class FakeBuffer : GpuBuffer
	{
		public FakeBuffer() => native = (IntPtr)0x1000;
		public void Forget() => native = default;
	}

	static bool IsEmpty( RenderAttributes attributes )
	{
		var empty = CRenderAttributes.Create();
		try
		{
			return CRenderAttributes.AreEqual( attributes.Get(), empty, true );
		}
		finally
		{
			empty.DeleteThis();
		}
	}

	[TestMethod]
	[DataRow( "IVolumetricFog" )]
	[DataRow( "ITonemapSystem" )]
	[DataRow( "VolumetricFog" )]
	[DataRow( "tonemapSystem" )]
	[DataRow( "volumeFogRenderer0" )]
	[DataRow( "outputColor" )]
	[DataRow( "outputDepth" )]
	[DataRow( "vrRefractColor" )]
	[DataRow( "vrDepthResolve" )]
	public void BufferUnderEnginePointerNameIsIgnored( string name )
	{
		using var buffer = new FakeBuffer();
		var attributes = new RenderAttributes();
		try
		{
			attributes.Set( (StringToken)"MyBuffer", buffer );
			Assert.IsFalse( IsEmpty( attributes ) );
			attributes.Clear();

			attributes.Set( (StringToken)name, buffer );
			Assert.IsTrue( IsEmpty( attributes ), "the buffer handle is in the table native reads engine objects from" );

			attributes.SetUntracked( (StringToken)name, buffer );
			Assert.IsTrue( IsEmpty( attributes ) );

			var target = new RenderAttributes();
			attributes.MergeTo( target );
			Assert.IsTrue( IsEmpty( target ) );
			target.Clear();
		}
		finally
		{
			attributes.Clear();
			buffer.Forget();
		}
	}

	[TestMethod]
	public void EnginePointerIsStillSetInternally()
	{
		var attributes = new RenderAttributes();
		attributes.SetPointer( "IVolumetricFog", (IntPtr)0x1000 );
		Assert.IsFalse( IsEmpty( attributes ) );

		attributes.SetPointer( "IVolumetricFog", IntPtr.Zero );
		attributes.Clear();
	}
}
