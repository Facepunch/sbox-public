using System.IO;
using System.Threading;

namespace Sandbox.Utility;

/// <summary>
/// Measures HTTP response bytes before decoding. Only the worker reading this response
/// calls the per-file counter, even when several packages are downloading at once.
/// </summary>
internal sealed class DownloadStream( Stream source, Action<int> received ) : Stream
{
	int Record( int bytes )
	{
		if ( bytes > 0 )
		{
			TextureWebStreaming.RecordNetworkBytes( bytes );
			received?.Invoke( bytes );
		}

		return bytes;
	}

	/// <inheritdoc/>
	public override int Read( byte[] buffer, int offset, int count ) => Record( source.Read( buffer, offset, count ) );

	/// <inheritdoc/>
	public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
		=> Record( await source.ReadAsync( buffer, cancellationToken ).ConfigureAwait( false ) );

	/// <inheritdoc/>
	public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken )
		=> ReadAsync( buffer.AsMemory( offset, count ), cancellationToken ).AsTask();

	/// <inheritdoc/>
	protected override void Dispose( bool disposing )
	{
		if ( disposing ) source.Dispose();

		base.Dispose( disposing );
	}

	/// <inheritdoc/>
	public override bool CanRead => source.CanRead;
	/// <inheritdoc/>
	public override bool CanSeek => false;
	/// <inheritdoc/>
	public override bool CanWrite => false;
	/// <inheritdoc/>
	public override long Length => throw new NotSupportedException();
	/// <inheritdoc/>
	public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
	/// <inheritdoc/>
	public override void Flush() { }
	/// <inheritdoc/>
	public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
	/// <inheritdoc/>
	public override void SetLength( long value ) => throw new NotSupportedException();
	/// <inheritdoc/>
	public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
}
