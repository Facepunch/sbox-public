using Borealis.Gpu;
using Borealis.Vulkan;

namespace Sandbox;

internal sealed partial class BorealisVulkanWindow
{
	/// <summary>
	/// Presents the last output again while the main thread is busy, then acquires an image for the next frame. Returns true
	/// after presenting.
	/// </summary>
	internal bool PresentAgain( Device gpu, TextureHandle output )
	{
		if ( target is null || swapChain is null || resizeWanted || Size.x < 1 || Size.y < 1 || !output.IsValid ) return false;

		try
		{
			// No frame begins while the main thread is away. Recycle completed lists here and wait for room before submitting
			// another, so every submission has a tracked list.
			RecyclePresentedAgain( gpu );
			if ( presentedAgain.Count >= MaxPresentedAgainKept ) return false;

			if ( !acquiredAhead )
			{
				if ( swapChain.Current.IsValid ) return false;
				acquiredAhead = AcquireImage();
				if ( !acquiredAhead ) return false;
			}

			// The display went in or out of HDR since the frame was converted for it: the next frame takes the image
			if ( swapChain.ColorSpace != presentedFor ) return false;

			var image = swapChain.Current;
			var from = gpu.InfoOf( output );
			var to = gpu.InfoOf( image );
			var width = Math.Min( from.Width, to.Width );
			var height = Math.Min( from.Height, to.Height );

			// Restore the output to its between-block layout. The swap-chain image can discard its previous contents.
			var list = gpu.BeginCommandList( QueueType.Graphics, "Present the last frame again" );
			SyncPoint submitted;
			try
			{
				list.Barrier( new TextureBarrier { Texture = output, OldLayout = ImageLayout.ShaderRead, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, MipCount = 1, LayerCount = 1 } );
				list.Barrier( new TextureBarrier { Texture = image, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, MipCount = 1, LayerCount = 1 } );
				list.Blit( output, (0, 0, width, height), image, (0, 0, width, height), Filter.Nearest );
				list.Barrier( new TextureBarrier { Texture = output, OldLayout = ImageLayout.CopySource, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, MipCount = 1, LayerCount = 1 } );
				list.Barrier( new TextureBarrier { Texture = image, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.Present, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.None, MipCount = 1, LayerCount = 1 } );
				RecordingPresentAgainForTests?.Invoke( list );
				submitted = gpu.Submit( list, default, swapChain );
			}
			catch
			{
				// Discard the recording to release the device gate. The main thread can reuse the acquired image.
				list.Discard();
				throw;
			}

			presentedAgain.Enqueue( (list, submitted) );
			acquiredAhead = false;
			swapChain.Present();
			PresentedAgain++;

			acquiredAhead = AcquireImage();
			return true;
		}
		catch ( GpuException e ) when ( e.IsDeviceLost )
		{
			// Leave any acquired image with the main thread, which handles device loss.
			acquiredAhead = swapChain.Current.IsValid;
			return false;
		}
	}

	// The lists presented again with and where each was submitted, oldest first, until the GPU is done with them
	readonly Queue<(CommandList List, SyncPoint Submitted)> presentedAgain = new();
	const int MaxPresentedAgainKept = 8;

	void RecyclePresentedAgain( Device gpu )
	{
		while ( presentedAgain.TryPeek( out var oldest ) && gpu.IsComplete( oldest.Submitted ) )
		{
			presentedAgain.Dequeue();

			// A later frame may already have recycled this list.
			gpu.TryRecycle( oldest.List, oldest.Submitted );
		}
	}

	/// <summary>
	/// For the tests: called with the list presenting again once it's recorded, before it's submitted. A throw stands for a
	/// copy or a submit that fails.
	/// </summary>
	internal static Action<CommandList> RecordingPresentAgainForTests;

	/// <summary>Frames presented again while the main thread was busy (<see cref="PresentAgain"/>), for the tests and stats.</summary>
	internal long PresentedAgain { get; private set; }
}
