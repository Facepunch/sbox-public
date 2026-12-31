
namespace Sandbox.Audio;

/// <summary>
/// An instance of a DspPreset. The actual processor creates one of these from
/// a DspPreset, and then uses it to process the audio buffers.
/// </summary>
class DspInstance
{
	global::DspInstance _native;

	internal DspInstance( global::DspInstance instance )
	{
		_native = instance;
	}

	~DspInstance()
	{
		MainThread.QueueDispose( _native );
	}

	public unsafe void Process( MixBuffer input, MixBuffer output, int channel )
	{
		fixed ( float* src = input.Buffer, dst = output.Buffer )
			_native.ProcessChannel( (IntPtr)src, (IntPtr)dst, channel );
		GC.KeepAlive( this );
	}

	internal void Dispose()
	{
		GC.SuppressFinalize( this );
		if ( _native.IsNull ) return;
		using var released = _native;
		_native = default;
	}
}
