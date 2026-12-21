using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;

namespace Sandbox.Speech;

/// <summary>
/// A speech synthesis stream. Lets you write text into speech and output it to a <see cref="SoundHandle"/>.
/// </summary>
public sealed class Synthesizer : IDisposable
{
	private bool _disposed;
	public record struct InstalledVoice( string Name, string Gender, string Age );

	private PromptBuilder Builder;

	// Made by the first thing that needs it, on the worker that speaks unless asked for sooner (each has a thread of its own: 3 ms)
	private SpeechSynthesizer _speechSynthesizer;
	private SpeechSynthesizer SpeechSynthesizer => _speechSynthesizer ??= NewSpeechSynthesizer( new WeakReference<Synthesizer>( this ) );

	// The voice and rate asked for, given to the synthesizer on the thread that speaks (selecting a voice loads it: 13-30 ms)
	private string _voice;
	private int? _rate;

	// What Play queued, in order: each speaks on a worker, and Dispose waits for them. Held only to queue, never while speaking:
	// games dispose a synthesizer just after its Play
	private readonly System.Threading.Lock _queue = new();
	private Task _lastSpeech = Task.CompletedTask;

	// Held by the worker while it sets the synthesizer up (making it, loading its voice)
	private readonly System.Threading.Lock _speaking = new();

	// The system's voices, read once (the registry, for every synthesizer: each chat message's, in a game that reads chat aloud)
	private static List<InstalledVoice> _systemVoices;

	/// <summary>
	/// Called by SpeechSynthesizer to populate viseme data.
	/// </summary>
	private Action<int, TimeSpan> OnVisemeReachedEvent { get; set; }

	private List<InstalledVoice> _installedVoices { get; set; }

	/// <summary>
	/// Gets a list of currently installed voices on the user's system.
	/// </summary>
	public ReadOnlyCollection<InstalledVoice> InstalledVoices
	{
		get => _installedVoices.AsReadOnly();
	}

	/// <summary>
	/// Gets the current voice being used by <see cref="SpeechSynthesizer"/>.
	/// </summary>
	public string CurrentVoice
	{
		get
		{
			if ( _voice is not null ) return _voice;
			lock ( _speaking ) return SpeechSynthesizer.Voice.Name;
		}
	}

	// Every synthesizer made, until DisposeLater has disposed it: none is finalized while it's still to be disposed (with this
	// wrapper unreachable, its wait handles were finalized first, and disposing it then, or its own finalizer, threw)
	private static readonly HashSet<SpeechSynthesizer> _alive = new();

	/// <summary>Synthesizers made and not yet disposed. For tests.</summary>
	internal static int AliveCount { get { lock ( _alive ) return _alive.Count; } }

	// Weak: VoiceSynthesis stores this handler and its worker thread roots it, so capturing this would block our finalizer forever
	private static SpeechSynthesizer NewSpeechSynthesizer( WeakReference<Synthesizer> weakSelf )
	{
		var synthesizer = new SpeechSynthesizer();
		lock ( _alive ) _alive.Add( synthesizer );
		synthesizer.VisemeReached += ( object obj, VisemeReachedEventArgs e ) =>
		{
			if ( !weakSelf.TryGetTarget( out var self ) || self.OnVisemeReachedEvent is null ) return;

			// Speech is made on a worker (Play): its callbacks reach the game on the main thread, as they did
			var (viseme, position) = (e.Viseme, e.AudioPosition);
			if ( ThreadSafe.IsMainThread ) self.OnVisemeReachedEvent?.Invoke( viseme, position );
			else MainThread.Queue( () => self.OnVisemeReachedEvent?.Invoke( viseme, position ) );
		};

		return synthesizer;
	}

	public Synthesizer()
	{
		Builder = new();

		_installedVoices = System.Threading.Volatile.Read( ref _systemVoices );
		if ( _installedVoices is null )
		{
			_installedVoices = SpeechSynthesizer.GetInstalledVoices()
				.Where( x => x.Enabled )
				// Convert to our record struct type
				.Select( x => new InstalledVoice() { Name = x.VoiceInfo.Name, Gender = x.VoiceInfo.Gender.ToString(), Age = x.VoiceInfo.Age.ToString() } )
				.ToList();
			System.Threading.Volatile.Write( ref _systemVoices, _installedVoices );
		}
	}

	~Synthesizer() => Dispose();

	/// <summary>Free the synthesizer once what <see cref="Play"/> queued has been spoken.</summary>
	public void Dispose()
	{
		lock ( _queue )
		{
			if ( _disposed ) return;
			_disposed = true;
			// Off the main thread: disposing waits for the synthesizer's own thread to end
			if ( _speechSynthesizer is not null || !_lastSpeech.IsCompleted )
				_lastSpeech.ContinueWith( _ => DisposeLater( _speechSynthesizer ), TaskScheduler.Default );
		}

		GC.SuppressFinalize( this );
	}

	private static void DisposeLater( SpeechSynthesizer synthesizer )
	{
		if ( synthesizer is null ) return;

		try
		{
			synthesizer.Dispose();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Disposing a speech synthesizer failed: {e.Message}" );
		}
		finally
		{
			lock ( _alive ) _alive.Remove( synthesizer );
		}
	}

	/// <summary>
	/// Tries to set the voice to a matching voice name installed on the user's system.
	/// </summary>
	/// <param name="voiceName"></param>
	/// <returns></returns>
	public Synthesizer TrySetVoice( string voiceName )
	{
		// Only set the voice if we have it installed.
		if ( InstalledVoices.Select( x => x.Name ).FirstOrDefault( x => x.Equals( voiceName, StringComparison.InvariantCulture ) ) != null )
		{
			_voice = voiceName;
		}
		return this;
	}

	/// <summary>
	/// Tries to set the voice matching gender and age criteria.
	/// </summary>
	/// <param name="gender"></param>
	/// <param name="age"></param>
	/// <returns></returns>
	public Synthesizer TrySetVoice( string gender = "Male", string age = null )
	{
		foreach ( var voice in InstalledVoices )
		{
			// Try to first set by gender, if the age isn't set
			if ( voice.Gender.ToString().Equals( gender, StringComparison.InvariantCulture ) && string.IsNullOrEmpty( age ) )
			{
				_voice = voice.Name;
			}
			if ( voice.Gender.ToString().Equals( gender, StringComparison.InvariantCulture )
				&& voice.Age.ToString().Equals( age, StringComparison.InvariantCulture ) )
			{
				_voice = voice.Name;
			}
		}
		return this;
	}

	/// <summary>
	/// Adds some text to the speech.
	/// </summary>
	/// <param name="input"></param>
	/// <returns></returns>
	public Synthesizer WithText( string input )
	{
		Builder.AppendText( input );
		return this;
	}

	/// <summary>
	/// Registers an action to fetch all viseme data.
	/// </summary>
	/// <param name="action"></param>
	/// <returns></returns>
	public Synthesizer OnVisemeReached( Action<int, TimeSpan> action )
	{
		OnVisemeReachedEvent += action;
		return this;
	}

	/// <summary>
	/// Sets the playback rate of the synthesizer.
	/// </summary>
	/// <param name="rate"></param>
	/// <returns></returns>
	public Synthesizer WithRate( int rate )
	{
		_rate = rate;
		return this;
	}

	/// <summary>
	/// Adds a break to the speech.
	/// </summary>
	/// <returns></returns>
	public Synthesizer WithBreak()
	{
		Builder.AppendBreak();
		return this;
	}

	/// <summary>
	/// Takes info from <see cref="Builder"/> and creates a <see cref="System.Speech.Synthesis.SpeechSynthesizer"/>, outputting to a stream object.
	/// Using <see cref="AudioStreamHelpers"/> we then read all the PCM samples, and write it to a SoundStream.
	/// This means it'll work like any other sound.
	/// </summary>
	/// <remarks>
	/// The sound plays at once and the speech is made on a worker, written to it when ready: made here, it held the frame
	/// for as long as the speech took to make (a chat message read aloud, 30-60 ms with the voice's loading).
	/// </remarks>
	/// <returns></returns>
	public SoundHandle Play()
	{
		const int sampleRate = 44100;

#pragma warning disable CA2000 // Dispose objects before losing scope
		// SoundStream will be disposed by finalizer like other resources (e.g. Textures).
		var soundStream = new SoundStream( sampleRate );
#pragma warning restore CA2000 // Dispose objects before losing scope

		// What's been asked so far is spoken; text added after goes to the next Play
		var prompt = Builder;
		Builder = new();
		var (voice, rate) = (_voice, _rate);

		lock ( _queue )
		{
			if ( _disposed ) throw new ObjectDisposedException( nameof( Synthesizer ) );
			_lastSpeech = _lastSpeech.ContinueWith( _ => Speak( prompt, voice, rate, soundStream, sampleRate ), TaskScheduler.Default );
		}

		return soundStream.Play();
	}

	// Make the speech on a worker and write it to the stream, then close it so it stops producing silent packets once the
	// buffer drains, allowing IsPlaying to go false
	private void Speak( PromptBuilder prompt, string voice, int? rate, SoundStream soundStream, int sampleRate )
	{
		try
		{
			using var stream = new MemoryStream();
			lock ( _speaking )
			{
				if ( voice is not null && SpeechSynthesizer.Voice.Name != voice ) SpeechSynthesizer.SelectVoice( voice );
				if ( rate is { } r ) SpeechSynthesizer.Rate = r;
				SpeechSynthesizer.SetOutputToAudioStream( stream, new SpeechAudioFormatInfo( sampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono ) );
			}

			// Not under the lock: Dispose, CurrentVoice and the next Play don't wait for it (the tasks keep the order)
			SpeechSynthesizer.Speak( prompt );
			SpeechSynthesizer.SetOutputToNull();

			stream.Seek( 0, SeekOrigin.Begin );
			var data = AudioStreamHelpers.ReadPcmSamplesToEnd( stream );
			if ( data.Length > 0 ) soundStream.WriteData( data );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Speech synthesis failed: {e.Message}" );
		}
		finally
		{
			soundStream.Close();
		}
	}

	/// <summary>
	/// A collection of helper methods to help read PCM samples. Taken mostly from https://github.com/Facepunch/sbox-arcade/
	/// </summary>
	private static class AudioStreamHelpers
	{
		private static short ReadPcmSample( byte[] buffer, int offset, int bps )
		{
			if ( bps != 16 )
			{
				throw new ArgumentException( "This function only supports 16-bit PCM data" );
			}

			short val = 0;
			for ( var i = 0; i < (bps >> 3); ++i )
			{
				val |= (short)(buffer[offset + i] << (8 * i));
			}

			return val;
		}

		[ThreadStatic]
		private static byte[] _sBuffer;

		private static int ReadPcmSamples( Stream stream, short[] dest )
		{
			const int bufferSize = 8192;
			const int channels = 1;
			const int bps = (int)AudioBitsPerSample.Sixteen;
			const int sampleSize = (bps >> 3) * channels;

			if ( _sBuffer == null )
			{
				_sBuffer = new byte[bufferSize];
			}

			var readAmount = (bufferSize / sampleSize) * sampleSize;
			var totalBytes = dest.Length * sampleSize;
			var readBytes = 0;
			var offset = 0;

			while ( readBytes < totalBytes )
			{
				var chunkBytes = stream.Read( _sBuffer, 0, Math.Min( readAmount, totalBytes - readBytes ) );
				if ( chunkBytes <= 0 ) break;

				readBytes += chunkBytes;

				var readSamples = chunkBytes / sampleSize;

				// Assumes channels = 1
				for ( var i = 0; i < readSamples; ++i )
				{
					dest[offset + i] = (short)ReadPcmSample( _sBuffer, i * sampleSize, bps );
				}

				offset += readSamples;
			}

			return readBytes / sampleSize;
		}

		public static short[] ReadPcmSamplesToEnd( Stream stream )
		{
			const int frameSize = 4096;

			var frames = new List<short[]>();
			var buffer = new short[frameSize];

			int read;
			while ( (read = ReadPcmSamples( stream, buffer )) > 0 )
			{
				var copy = new short[read];
				Array.Copy( buffer, copy, read );
				frames.Add( copy );
			}

			return frames.SelectMany( x => x ).ToArray();
		}
	}

}
