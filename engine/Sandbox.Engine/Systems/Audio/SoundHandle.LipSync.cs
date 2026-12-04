namespace Sandbox;

public partial class SoundHandle
{
	/// <summary>
	/// Access lipsync processing.
	/// </summary>
	public LipSyncAccessor LipSync { get; private init; } = new();

	public class LipSyncAccessor
	{
		/// <summary>
		/// A list of 15 lipsync viseme weights. Requires <see cref="Enabled"/> to be true.
		/// </summary>
		public IReadOnlyList<float> Visemes => _context?.VisemesReadOnly ?? [];

		/// <summary>
		/// The viseme weights as a raw array for the engine's per-frame readers - no
		/// allocation, no interface dispatch. Null while not <see cref="Enabled"/>.
		/// </summary>
		internal float[] VisemeWeights => _context?.Visemes;

		/// <summary>
		/// Count from start of recognition.
		/// </summary>
		public int FrameNumber => _context?.FrameNumber ?? 0;

		/// <summary>
		/// Frame delay in milliseconds.
		/// </summary>
		public int FrameDelay => _context?.FrameDelay ?? 0;

		/// <summary>
		/// Laughter score for the current audio frame.
		/// </summary>
		public float LaughterScore => _context?.LaughterScore ?? 0;

		/// <summary>
		/// Enables lipsync processing.
		/// </summary>
		public bool Enabled
		{
			get => _context is not null;
			set
			{
				if ( value == Enabled )
					return;

				if ( value )
				{
					_context = new LipSyncContext();
					_owned = true;
				}
				else
				{
					Release();
				}
			}
		}

		// Volatile so the mix thread sees a swap without a lock. It holds on to the one it read for the
		// rest of that mix, which is safe: a released context is only destroyed at the start of the next.
		volatile LipSyncContext _context;

		// Did we create _context, or is it borrowed from something that outlives this sound?
		bool _owned;

		internal LipSyncAccessor()
		{
		}

		/// <summary>
		/// Analyse into <paramref name="context"/>, which the caller owns and releases, instead of a
		/// context of our own. Null stops analysing.
		/// </summary>
		internal void Use( LipSyncContext context )
		{
			if ( _context == context )
				return;

			Release();
			_context = context;
		}

		/// <summary>
		/// Stop analysing, releasing the context if it's ours.
		/// </summary>
		internal void Release()
		{
			var context = _context;
			_context = null;

			if ( _owned )
				context?.Release();

			_owned = false;
		}

		internal void ProcessLipSync( Audio.MixBuffer buffer ) => _context?.Process( buffer );
	}
}
