namespace PhoneBridge.Services;

/// <summary>
/// The iPhone camera as seen by the PC: the latest frame (a JPEG) plus some live stats.
/// The web server writes frames in; the window's preview and the virtual webcam read them out.
///
/// Only the newest frame is kept. Anyone who's behind simply skips to it, so a slow reader
/// can never make the picture lag further and further behind (the problem the screen
/// mirroring had before frame-dropping was turned back on).
/// </summary>
public sealed class CameraService
{
	readonly object _lock = new();
	byte[]? _latest;
	long _frameNumber;
	TaskCompletionSource _nextFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
	readonly Queue<DateTime> _recent = new(); // arrival times over the last second, for the fps counter

	public bool Connected { get; private set; }
	public int Width { get; private set; }
	public int Height { get; private set; }
	public string Facing { get; private set; } = "";

	/// <summary>Raised (on a server thread) for every frame. Handlers must be quick.</summary>
	public event Action<byte[]>? FrameArrived;

	/// <summary>Raised when the phone connects, disconnects, or changes size or camera.</summary>
	public event Action? StatusChanged;

	public double Fps
	{
		get { lock (_lock) { Trim(DateTime.UtcNow); return _recent.Count; } }
	}

	public byte[]? LatestJpeg { get { lock (_lock) return _latest; } }

	public void OnConnected()
	{
		Connected = true;
		StatusChanged?.Invoke();
	}

	public void OnDisconnected()
	{
		Connected = false;
		lock (_lock) { _latest = null; _recent.Clear(); }
		StatusChanged?.Invoke();
	}

	public void OnInfo(int width, int height, string facing)
	{
		Width = width;
		Height = height;
		Facing = facing;
		StatusChanged?.Invoke();
	}

	public void OnFrame(byte[] jpeg)
	{
		TaskCompletionSource done;
		lock (_lock)
		{
			_latest = jpeg;
			_frameNumber++;
			var now = DateTime.UtcNow;
			_recent.Enqueue(now);
			Trim(now);
			// Wake everyone waiting for "the next frame", and set up a fresh signal for the one after.
			done = _nextFrame;
			_nextFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
		}
		done.TrySetResult();
		FrameArrived?.Invoke(jpeg);
	}

	/// <summary>
	/// Waits until a frame newer than <paramref name="after"/> exists and returns it with its number.
	/// Used to stream to the virtual webcam: always the newest frame, never a backlog.
	/// </summary>
	public async Task<(byte[] Jpeg, long Number)> NextFrameAsync(long after, CancellationToken ct)
	{
		while (true)
		{
			Task wait;
			lock (_lock)
			{
				if (_latest is not null && _frameNumber > after) return (_latest, _frameNumber);
				wait = _nextFrame.Task;
			}
			await wait.WaitAsync(ct).ConfigureAwait(false);
		}
	}

	void Trim(DateTime now)
	{
		while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromSeconds(1)) _recent.Dequeue();
	}
}
