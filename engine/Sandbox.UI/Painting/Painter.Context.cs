using Sandbox.Rendering;

namespace Sandbox;

public readonly ref partial struct Painter
{
	/// <summary>
	/// Holds drawing state and manages recordings into a command list.
	/// </summary>
	internal class Context : PaintCommandList.IResource
	{
		internal readonly List<Sandbox.UI.GPUBoxInstance> TextInstances = [];

		internal readonly PainterBatcher Batcher;
		internal PaintCommandList CommandList => Batcher.CommandList;
		PainterBatcher.Checkpoint _start;
		int _commandStart;
		PainterBatcher.Target _target;
		Context _nested;

		public State State;
		internal bool HasState;
		internal BlendMode InitialBlendMode;
		internal int DestinationDepth;
		internal string ActiveLayer;
		internal Matrix LegacyTransform = Matrix.Identity;
		internal BlendMode LegacyBlendMode;

		public float ScaleToScreen = 1;
		public float InheritedOpacity = 1;
		public Rect Bounds;
		public Matrix BaseTransform = Matrix.Identity;
		internal long Recording { get; private set; }
		bool _active;
		int _thread;

		internal Context( PaintCommandList commandList ) : this( new PainterBatcher( commandList ) )
		{
			commandList.RegisterResource( this );
		}

		Context( PainterBatcher batcher )
		{
			Batcher = batcher;
		}

		internal static Context Get( PaintCommandList commandList )
		{
			ArgumentNullException.ThrowIfNull( commandList );

			lock ( commandList.SyncRoot )
			{
				return commandList.FindResource<Context>() ?? new Context( commandList );
			}
		}

		internal void InitializeState()
		{
			if ( HasState ) return;
			State = new() { OverrideBlendMode = InitialBlendMode };
			HasState = true;
		}

		void ClearState()
		{
			State = default;
			HasState = false;
		}

		internal void ResetDrawingState( BlendMode blendMode )
		{
			HasState = false;
			InitialBlendMode = blendMode;
		}

		internal Painter Begin( Rect bounds, bool legacy = false, bool mapScreenPixels = false )
		{
			lock ( CommandList.SyncRoot )
			{
				if ( IsPainting && DestinationDepth > 0 )
				{
					_nested ??= new Context( Batcher );
					_nested.LegacyTransform = LegacyTransform;
					_nested.LegacyBlendMode = LegacyBlendMode;
					return _nested.Begin( bounds, legacy, mapScreenPixels );
				}

				if ( IsPainting )
				{
					Reset();
					Batcher.Rewind( _start );
					CommandList.Rewind( _commandStart );
					Batcher.Destination = _target;
				}

				_start = Batcher.GetCheckpoint();
				_target = Batcher.Destination;
				Batcher.Destination = new();
				_commandStart = CommandList.GetCheckpoint();
				Batcher.Destination.MapScreenPixels = mapScreenPixels;
				ResetDrawingState( legacy ? LegacyBlendMode : BlendMode.Normal );
				InitializeState();
				Recording++;
				ScaleToScreen = 1;
				InheritedOpacity = 1;
				Bounds = bounds;
				BaseTransform = legacy ? LegacyTransform : Matrix.Identity;
				_thread = Environment.CurrentManagedThreadId;
				_active = true;
				return new Painter( this, ownsContext: true );
			}
		}

		/// <summary>
		/// Starts recording into this context's list as if it went on where <paramref name="parent"/> is painting now: the
		/// same destination, clip, opacity and blend mode. For a panel subtree kept in a list of its own, which the parent's
		/// list inserts. Call on a list just reset.
		/// </summary>
		internal Painter BeginInherited( Context parent )
		{
			lock ( CommandList.SyncRoot )
			{
				if ( IsPainting ) throw new InvalidOperationException( "Finish painting before starting again." );

				_start = Batcher.GetCheckpoint();
				_target = Batcher.Destination;
				Batcher.Destination = parent.Batcher.Destination;
				Batcher.Destination.ForgetSpatial(); // Its row indices are the parent's tables'
				_commandStart = CommandList.GetCheckpoint();
				ResetDrawingState( parent.InitialBlendMode );
				InitializeState();
				Recording++;
				ScaleToScreen = parent.ScaleToScreen;
				InheritedOpacity = parent.InheritedOpacity;
				Bounds = parent.Bounds;
				BaseTransform = parent.BaseTransform;
				DestinationDepth = parent.DestinationDepth;
				LegacyTransform = parent.LegacyTransform;
				LegacyBlendMode = parent.LegacyBlendMode;
				_thread = Environment.CurrentManagedThreadId;
				_active = true;
				return new Painter( this, ownsContext: true );
			}
		}

		internal Painter Painter => IsActive ? new Painter( this ) : throw new ObjectDisposedException( nameof( Painter ), "The paint context has ended." );
		internal bool IsActive => _active && _thread == Environment.CurrentManagedThreadId;
		internal bool IsPainting => _active;
		internal bool CanClear => ActiveLayer is null && DestinationDepth == 0;

		internal void End()
		{
			lock ( CommandList.SyncRoot )
			{
				if ( !_active ) return;
				if ( _thread != Environment.CurrentManagedThreadId ) throw new InvalidOperationException( "End painting on the thread that began it." );
				if ( ActiveLayer is not null ) throw new InvalidOperationException( "Dispose layers before ending painting." );
				_active = false;
				try
				{
					OnEnd();
				}
				finally
				{
					ClearState();
					Batcher.RestoreScopeDepth( _start );
					Batcher.Destination = _target;
				}
			}
		}

		protected virtual void OnEnd()
		{
			Batcher.Flush();
			Batcher.UploadTables();
		}

		internal void Reset()
		{
			if ( _active && _thread != Environment.CurrentManagedThreadId )
				throw new InvalidOperationException( "Reset painting on the thread that began it." );

			_nested?.Reset();
			_active = false;
			Recording++;
			DestinationDepth = 0;
			ActiveLayer = null;
			ClearState();
		}

		void PaintCommandList.IResource.BeginExecute()
		{
			// The render thread replays the list as its frame was handed over, while the main thread may paint the next one
			for ( var context = this; context is not null && !BufferServices.OnRenderThread(); context = context._nested )
			{
				if ( context.IsPainting )
					throw new InvalidOperationException( "Finish painting before executing the command list." );
			}

			Batcher.BeginExecute();
		}

		void PaintCommandList.IResource.Reset()
		{
			Reset();
			Batcher.Clear();
			LegacyTransform = Matrix.Identity;
			LegacyBlendMode = BlendMode.Normal;
		}
	}
}
