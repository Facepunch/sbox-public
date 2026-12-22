using Borealis.Backend;
using Borealis.Source2.Materials;
using Borealis.Vulkan;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

internal sealed partial class BorealisVulkanRenderBackend
{
	// A missing level has no GPU dependency until its bytes are ready. Copies chained
	// through that level share the read even if the first destination changes again.
	sealed class CopyRead( TextureStreamSource source, StreamedTexture stream, int first, int end )
	{
		internal readonly Task<TextureFile> Task = BackendDevice.Read( () => TextureStreamSource.ReadForCopy( source, stream, first, end ) );
		internal readonly object Identity = (object)source ?? stream;
		internal int References;

		internal void Release()
		{
			if ( --References != 0 ) return;
			if ( Task.IsCompletedSuccessfully )
			{
				Task.Result.Release();
				return;
			}
			// An abandoned read can outlive both the list that requested it and the device.
			Task.ContinueWith( static task =>
			{
				if ( task.IsCompletedSuccessfully ) task.Result.Release();
				else _ = task.Exception;
			}, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default );
		}
	}

	readonly record struct PendingMip( CopyRead Read, int Level );

	sealed class CopyTarget( Texture texture, TextureHandle image, TextureStreamSource original )
	{
		internal readonly TextureHandle Image = image;
		internal readonly TextureStreamSource Original = original;
		internal readonly int Version = texture.DirtyVersion;
		internal readonly Dictionary<(int Mip, int Layer), PendingMip> Writes = new();

		internal void Set( (int Mip, int Layer) key, PendingMip value )
		{
			if ( value.Read is not null ) value.Read.References++;
			if ( Writes.Remove( key, out var previous ) ) previous.Read.Release();
			if ( value.Read is not null ) Writes.Add( key, value );
		}
	}

	// Accessed by the thread recording graphics work and at the joined frame boundary.
	readonly Dictionary<Texture, CopyTarget> pendingCopies = new();
	internal int PendingCopies => pendingCopies.Count;

	CopyTarget PendingTarget( Texture texture )
	{
		if ( !pendingCopies.TryGetValue( texture, out var target ) ) return null;
		if ( texture.IsValid && !texture.DrawnByView && texture.DirtyVersion == target.Version &&
			(target.Original is null ? textures.TryGetValue( texture, out var backing ) && backing.Handle == target.Image
				: TextureStreamSource.SourceOf( texture ) == target.Original) ) return target;

		CancelCopy( texture, partialWrite: texture.IsValid && texture.DirtyVersion != target.Version && texture.LastPartialUpdate == texture.DirtyVersion );
		return null;
	}

	bool warnedPartialCopy;

	void CancelCopy( Texture texture, bool partialWrite = false )
	{
		if ( !pendingCopies.Remove( texture, out var target ) ) return;
		if ( partialWrite && !warnedPartialCopy )
		{
			warnedPartialCopy = true;
			Log.Warning( $"A write to '{texture.SourceName}' cancelled a pending texture copy. The write uses the previous contents and the cancelled copy will not be applied. Request the source mips before copying if the write depends on them." );
		}
		foreach ( var write in target.Writes.Values ) write.Read.Release();
		if ( target.Original is null ) return;
		context.Forget( target.Image );
		gpu.Destroy( target.Image );
	}

	void CopyLevel( Texture source, int sourceMip, int sourceLayer, Texture destination, int mip, int layer )
	{
		var input = PendingTarget( source );
		var from = input?.Image ?? SampledTextureOf( source );
		PendingMip pending = default;
		input?.Writes.TryGetValue( (sourceMip, sourceLayer), out pending );
		var target = PendingTarget( destination );
		var key = (mip, layer);

		if ( target is null && TextureStreamSource.SourceOf( destination ) is { } original )
			target = PrepareCopyTarget( destination, original, mip );

		TakeViewPixels( destination );
		var to = target?.Image ?? TextureOf( destination );
		if ( input is null && MaterialTextureOf( source )?.Stream is { } stream )
		{
			// ResidentTop can already describe a replacement waiting for a fence.
			var info = gpu.InfoOf( from );
			int missing = MipsShort( Math.Max( source.Width, source.Height ), Math.Max( info.Width, info.Height ) );
			if ( sourceMip < missing )
			{
				var origin = TextureStreamSource.SourceOf( source );
				// Reissuing the same copy each frame must not continually restart a slow read.
				if ( target is not null && target.Writes.TryGetValue( key, out var old ) &&
					old.Level == sourceMip && old.Read.Identity == ((object)origin ?? stream) ) return;

				pending = new( new CopyRead( origin, stream, sourceMip, sourceMip + 1 ), sourceMip );
			}
			else sourceMip -= missing;
		}

		if ( pending.Read is not null )
		{
			target ??= new CopyTarget( destination, to, null );
			target.Set( key, pending );
			pendingCopies[destination] = target;
			return;
		}

		gpu.CheckCopy( from, sourceMip, sourceLayer, to, mip, layer );
		context.CopyTexture( from, sourceMip, sourceLayer, to, mip, layer );
		if ( target is null ) return;
		target.Set( key, default );
		if ( target.Writes.Count == 0 ) FinishCopy( destination, target );
	}

	// Keep the old streamed image visible until its private, writable replacement is complete.
	// Resident levels stay on the GPU. Only missing, untouched levels need an archive read.
	CopyTarget PrepareCopyTarget( Texture texture, TextureStreamSource source, int overwritten )
	{
		FlushGameDraws();
		var tail = source.Tail;
		var resident = MaterialTextureOf( texture );
		var image = gpu.CreateTexture( TextureInfo.Texture2D( tail.Width, tail.Height, tail.Format, tail.Mips, texture.SourceName ) );
		var target = new CopyTarget( texture, image, source );
		pendingCopies.Add( texture, target );
		try
		{
			context.Track( image, ImageLayout.Undefined );
			context.PrepareNative( image, ImageLayout.CopyDestination, true );
			int held = resident is null ? tail.Mips : tail.Mips - gpu.InfoOf( resident.Handle ).Mips;
			if ( resident is not null )
			{
				context.PrepareNative( resident.Handle, ImageLayout.CopySource, false );
				for ( int level = held; level < tail.Mips; ++level )
				{
					if ( level != overwritten ) list.CopyTextureSubresource( resident.Handle, level - held, 0, image, level, 0 );
				}
				context.PrepareNative( resident.Handle, resident.Layout, false );
			}
			for ( int level = tail.TopMip; level < held; ++level )
			{
				if ( level != overwritten )
					list.UpdateTexture( image, tail.Mip( level ), level, 0, Math.Max( 1, tail.Width >> level ), Math.Max( 1, tail.Height >> level ) );
			}
			context.PrepareNative( image, ImageLayout.ShaderRead, false );

			int top = Math.Min( held, tail.TopMip );
			int first = overwritten == 0 ? 1 : 0;
			if ( overwritten == top - 1 ) top--;
			if ( first < top )
			{
				var read = new CopyRead( source, null, first, top );
				for ( int i = first; i < top; ++i )
					if ( i != overwritten ) target.Set( (i, 0), new( read, i ) );
			}
			return target;
		}
		catch
		{
			CancelCopy( texture );
			throw;
		}
	}

	void FinishCopy( Texture texture, CopyTarget target )
	{
		pendingCopies.Remove( texture );
		foreach ( var write in target.Writes.Values ) write.Read.Release();
		if ( target.Original is null ) return;
		TextureStreamSource.Detach( texture, texture.Mips );
		InstallCopy( texture, target.Image, Interlocked.Increment( ref backingGeneration ) );
	}

	// Poll once at the frame boundary. A slow target never holds up an unrelated one.
	void PublishCopies()
	{
		if ( pendingCopies.Count == 0 ) return;
		using var uploads = gpu.DeferUploads();
		foreach ( var texture in pendingCopies.Keys )
		{
			var target = PendingTarget( texture );
			if ( target is null ) continue;
			var info = gpu.InfoOf( target.Image );
			long bytes = 0;
			bool ready = true;
			foreach ( var (key, write) in target.Writes )
			{
				var task = write.Read.Task;
				if ( !task.IsCompleted ) { ready = false; continue; }
				if ( task.IsCompletedSuccessfully )
				{
					var file = task.Result;
					if ( file.Format.Linear() == info.Format.Linear()
						&& Math.Max( file.Width >> write.Level, 1 ) == Math.Max( info.Width >> key.Mip, 1 )
						&& Math.Max( file.Height >> write.Level, 1 ) == Math.Max( info.Height >> key.Mip, 1 ) )
					{
						bytes += file.MipBytes( write.Level );
						continue;
					}
				}
				Log.Warning( $"Texture copy to {texture.SourceName} failed: {task.Exception?.GetBaseException().Message ?? "incompatible mip"}" );
				CancelCopy( texture );
				ready = false;
				break;
			}
			// Publish each destination as a unit. The budget admits one oversized copy
			// in an empty frame, just as it does for other indivisible uploads.
			if ( !ready || !services.Uploads.Admits( UploadUse.Textures, 0, bytes ) ) continue;

			var into = gpu.DeferredList;
			into.Barrier( TextureBarrier.Transition( target.Image, context.LayoutOf( target.Image ), ImageLayout.CopyDestination,
				PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			foreach ( var (key, write) in target.Writes )
			{
				into.UpdateTexture( target.Image, write.Read.Task.Result.Mip( write.Level ), key.Mip, key.Layer,
					Math.Max( info.Width >> key.Mip, 1 ), Math.Max( info.Height >> key.Mip, 1 ) );
			}
			into.Barrier( TextureBarrier.Transition( target.Image, ImageLayout.CopyDestination, ImageLayout.ShaderRead,
				PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
			services.Uploads.Charge( UploadUse.Textures, bytes );
			context.Track( target.Image, ImageLayout.ShaderRead );
			FinishCopy( texture, target );
		}
	}
}
