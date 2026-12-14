// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Reflection;

namespace Nerdbank.JsonRpc;

/// <summary>
/// An <see cref="IAsyncEnumerable{T}"/> that carries JSON-RPC transmission settings and, optionally,
/// values that were produced ahead of time so they can ride along in the message that carries the enumerable.
/// </summary>
/// <typeparam name="T">The type of value produced by the sequence.</typeparam>
internal sealed class RpcEnumerable<T> : IAsyncEnumerable<T>, IRpcEnumerable
{
	private readonly IAsyncEnumerable<T> inner;
	private InboundRequestCancellation? requestCancellation;
	private OwnedCancellation? enumerationCancellation;
	private IAsyncEnumerator<T>? startedEnumerator;
	private List<T>? prefetchedValues;
	private bool exhausted;
	private bool enumeratorAcquired;

	/// <summary>Initializes a new instance of the <see cref="RpcEnumerable{T}"/> class.</summary>
	/// <param name="inner">The sequence being decorated.</param>
	/// <param name="settings">The settings to apply when this sequence is transmitted over JSON-RPC.</param>
	internal RpcEnumerable(IAsyncEnumerable<T> inner, JsonRpcEnumerableSettings settings)
	{
		this.inner = inner;
		this.Settings = settings;
	}

	/// <inheritdoc/>
	public JsonRpcEnumerableSettings Settings { get; }

	/// <inheritdoc/>
	public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
	{
		if (this.exhausted)
		{
			IReadOnlyList<T> values = this.prefetchedValues ?? (IReadOnlyList<T>)Array.Empty<T>();
			this.prefetchedValues = null;
			return values.AsAsyncEnumerable().GetAsyncEnumerator(cancellationToken);
		}

		if (this.startedEnumerator is null)
		{
			return this.inner.GetAsyncEnumerator(cancellationToken);
		}

		// Prefetch already started the only enumerator this wrapper can own. A second acquire would keep
		// the first caller's token (often CancellationToken.None) and drop any values buffered later.
		if (this.enumeratorAcquired)
		{
			throw new InvalidOperationException("A partially prefetched sequence may only be enumerated once.");
		}

		// Prefetch started the iterator with a token owned by this sequence. The request token that
		// was current during prefetch is disposed when that request completes, so later pulls and
		// shutdown must cancel this token instead.
		this.enumeratorAcquired = true;
		OwnedCancellation cancellation = this.enumerationCancellation!;
		CancellationTokenRegistration registration = default;
		if (cancellationToken.CanBeCanceled && !cancellationToken.Equals(cancellation.Token))
		{
			registration = cancellationToken.Register(static state => ((OwnedCancellation)state!).CancelFromLinkedToken(), cancellation);
		}

		List<T>? pending = this.prefetchedValues;
		this.prefetchedValues = null;
		IAsyncEnumerator<T> started = this.startedEnumerator;
		IAsyncEnumerator<T> enumerator = pending is { Count: > 0 } ? new PrependingEnumerator(pending, started) : started;
		return new LinkedEnumerator(enumerator, cancellation, registration);
	}

	/// <inheritdoc/>
	public void AttachRequestCancellation(InboundRequestCancellation cancellation) => this.requestCancellation ??= cancellation;

	/// <inheritdoc/>
	public ValueTask PrefetchAsync(CancellationToken cancellationToken)
		=> this.Settings.Prefetch > 0 && this.prefetchedValues is null
			? this.PrefetchAsync(this.Settings.Prefetch, cancellationToken)
			: default;

	/// <summary>Produces up to <paramref name="count"/> values immediately so they can accompany the enumerable on the wire.</summary>
	/// <param name="count">The maximum number of values to produce.</param>
	/// <param name="cancellationToken">A token to cancel value production.</param>
	/// <returns>A task that completes when the values have been produced or the sequence has ended.</returns>
	internal async ValueTask PrefetchAsync(int count, CancellationToken cancellationToken)
	{
		if (this.exhausted)
		{
			return;
		}

		if (this.enumeratorAcquired)
		{
			throw new InvalidOperationException("A partially prefetched sequence cannot buffer more values after enumeration has started.");
		}

		// An inbound request token is the one the target method already captured, and this sequence holds
		// a lease on it. Any other caller token is only an input: canceling the source behind it would
		// also cancel unrelated work that shares that token, including the call that is sending this sequence.
		// An inbound request that has already begun canceling is left alone, because its callbacks still
		// run on the shutdown stack and registering the iterator there can block Completion.
		if (this.enumerationCancellation is null)
		{
			if (this.requestCancellation is InboundRequestCancellation request && request.TryArmEnumeration())
			{
				this.enumerationCancellation = OwnedCancellation.Adopt(request);
			}
			else
			{
				this.enumerationCancellation = OwnedCancellation.Create();
			}
		}

		// Link the caller only for this prefetch. Skip it when the caller token is the iterator token:
		// registering a callback on that token would run during its own cancellation.
		CancellationTokenRegistration requestRegistration = default;
		if (cancellationToken.CanBeCanceled && !cancellationToken.Equals(this.enumerationCancellation.Token))
		{
			requestRegistration = cancellationToken.Register(static state => ((OwnedCancellation)state!).CancelFromLinkedToken(), this.enumerationCancellation);
		}

		// A previous prefetch may already own an enumerator. Capturing it before the token check means a
		// canceled repeat prefetch still disposes that enumerator instead of dropping it.
		IAsyncEnumerator<T>? enumerator = this.startedEnumerator;
		bool keepEnumerator = false;
		try
		{
			// The caller registration only queues cancellation, so a token that is already canceled would otherwise
			// let a synchronous iterator produce every requested value before that work runs.
			cancellationToken.ThrowIfCancellationRequested();
			if (this.startedEnumerator is null)
			{
				// A cancel queued from inside GetAsyncEnumerator must not cancel this token until the
				// compiler-linked source has been observed. Parent cancellation is what runs that link,
				// and doing it first lets disposal drop callbacks that have not been snapshotted.
				// The start thread itself does not wait, so an inline cancel cannot deadlock on itself.
				this.enumerationCancellation.BeginStartingEnumerator();
				try
				{
					this.startedEnumerator = this.inner.GetAsyncEnumerator(this.enumerationCancellation.Token);

					// When the iterator captured a different token, the compiler observes a linked source.
					// Remember it before any await so cancellation can reach that source ahead of prefetch-token callbacks.
					this.enumerationCancellation.ObserveStartedEnumerator(this.startedEnumerator);
				}
				finally
				{
					this.enumerationCancellation.CompleteStartingEnumerator();
				}
			}

			enumerator = this.startedEnumerator;
			List<T> values = this.prefetchedValues ?? new List<T>(count);
			while (values.Count < count)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
				{
					this.exhausted = true;
					break;
				}

				values.Add(enumerator.Current);
			}

			this.prefetchedValues = values;
			keepEnumerator = !this.exhausted;
		}
		finally
		{
			// An already-canceled caller runs CancelFromLinkedToken inside Register, before
			// ThrowIfCancellationRequested can start the enumerator. CancelCore waits until that
			// start is marked finished. Skipping it must still complete the handshake, or the
			// queued worker waits forever and Release cannot drop the owner.
			this.enumerationCancellation?.CompleteStartingEnumerator();

			if (!keepEnumerator)
			{
				this.startedEnumerator = null;
				try
				{
					if (enumerator is not null)
					{
						// Wait until the token the iterator observes is canceled, then drop the wait
						// before DisposeAsync releases a compiler-linked source that owns the handle.
						await this.enumerationCancellation!.WaitUntilSignaledAsync().ConfigureAwait(false);
						this.enumerationCancellation.DetachWait();
						await enumerator.DisposeAsync().ConfigureAwait(false);
					}
				}
				finally
				{
#pragma warning disable VSTHRD103 // Unregistering a cancellation callback is synchronous.
					requestRegistration.Dispose();
#pragma warning restore VSTHRD103
					this.enumerationCancellation?.DetachWait();
					this.enumerationCancellation?.Release();
					this.enumerationCancellation = null;
				}
			}
			else
			{
#pragma warning disable VSTHRD103 // Unregistering a cancellation callback is synchronous.
				requestRegistration.Dispose();
#pragma warning restore VSTHRD103
			}
		}
	}

	/// <summary>
	/// Removes and returns the values that were produced ahead of time, reporting whether the sequence
	/// ended while producing them.
	/// </summary>
	/// <returns>
	/// The prefetched values, and a value indicating whether the sequence is known to be complete,
	/// meaning no token needs to be sent for the consumer to ask for more.
	/// </returns>
	internal (IReadOnlyList<T> Values, bool Finished) TearOffPrefetchedElements()
	{
		IReadOnlyList<T> values = this.prefetchedValues ?? (IReadOnlyList<T>)Array.Empty<T>();
		this.prefetchedValues = null;
		return (values, this.exhausted);
	}

	/// <summary>Yields a buffered prefix before continuing with an enumerator that has already been advanced.</summary>
	private sealed class PrependingEnumerator(List<T> prefix, IAsyncEnumerator<T> inner) : IAsyncEnumerator<T>
	{
		private int index = -1;

		/// <inheritdoc/>
		public T Current => this.index >= 0 && this.index < prefix.Count ? prefix[this.index] : inner.Current;

		/// <inheritdoc/>
		public ValueTask DisposeAsync() => inner.DisposeAsync();

		/// <inheritdoc/>
		public ValueTask<bool> MoveNextAsync()
		{
			if (this.index + 1 < prefix.Count)
			{
				this.index++;
				return new ValueTask<bool>(true);
			}

			this.index = prefix.Count;
			return inner.MoveNextAsync();
		}
	}

	/// <summary>Forwards an already started enumerator and releases the token that keeps it cancellable.</summary>
	/// <param name="inner">The enumerator to forward to.</param>
	/// <param name="cancellation">The token source passed to <paramref name="inner"/>, released with it.</param>
	/// <param name="registration">The registration that cancels <paramref name="cancellation"/> when a later caller cancels.</param>
	private sealed class LinkedEnumerator(IAsyncEnumerator<T> inner, OwnedCancellation cancellation, CancellationTokenRegistration registration) : IAsyncEnumerator<T>
	{
		/// <inheritdoc/>
		public T Current => inner.Current;

		/// <inheritdoc/>
		public ValueTask<bool> MoveNextAsync() => inner.MoveNextAsync();

		/// <inheritdoc/>
		public async ValueTask DisposeAsync()
		{
			try
			{
				// Wait until the token the iterator observes is canceled, not until its callbacks return,
				// so a callback can block on disposal. A compiler-linked token is canceled before callbacks
				// on the prefetch token; waiting on the prefetch wait handle instead lets disposal drop the link.
				await cancellation.WaitUntilSignaledAsync().ConfigureAwait(false);
				cancellation.DetachWait();
				await inner.DisposeAsync().ConfigureAwait(false);
			}
			finally
			{
#pragma warning disable VSTHRD103 // Unregistering a cancellation callback is synchronous.
				registration.Dispose();
#pragma warning restore VSTHRD103
				cancellation.Release();
			}
		}
	}

	/// <summary>
	/// A token source whose cancellation is queued off the caller.
	/// Connection shutdown cancels through this source, and a callback that waits for
	/// <see cref="JsonRpc.Completion"/> must not run on the path that signals that completion.
	/// </summary>
	private sealed class OwnedCancellation
	{
#if NETSTANDARD2_0
		/// <summary>
		/// <see langword="true"/> when the last callback registered on a token runs before older ones.
		/// </summary>
		/// <remarks>
		/// .NET Framework buckets callbacks by thread id and walks those buckets from the lowest index.
		/// A sentinel registered on the cancel worker can run after an iterator callback that waits for
		/// disposal, and waiting for the sentinel then deadlocks. Core runtimes invoke callbacks strictly
		/// last-registered first, so the sentinel is a real snapshot barrier there.
		/// </remarks>
		private static readonly bool LinkedCallbacksRunStrictlyFirst =
			typeof(CancellationTokenSource).Assembly.FullName is not string name || !name.StartsWith("mscorlib,", StringComparison.Ordinal);
#endif

		private readonly CancellationTokenSource source;
		private readonly InboundRequestCancellation? lease;
		private readonly bool ownsSource;
		private readonly object gate = new();
		private CancellationTokenSource? compilerLinked;
		private RegisteredWaitHandle? waitRegistration;
		private TaskCompletionSource<bool>? signaled;
		private ManualResetEventSlim? linkedFlag;
		private ManualResetEventSlim? linkedCallbacksEntered;
		private CancellationTokenRegistration linkedSentinel;
		private bool published;
		private bool cancelScheduled;
		private bool cancelFinished;
		private int pendingCancels;
		private bool disposeRequested;
		private bool released;
		private bool enumeratorObserved;
		private int enumeratorStartThreadId;
		private int waitArmed;

		private OwnedCancellation(CancellationTokenSource source, InboundRequestCancellation? lease, bool ownsSource)
		{
			this.source = source;
			this.lease = lease;
			this.ownsSource = ownsSource;
		}

		/// <summary>Gets the token observed by the started enumerator.</summary>
		internal CancellationToken Token => this.source.Token;

		/// <summary>Creates a source owned entirely by the sequence.</summary>
		/// <returns>The cancellation owner.</returns>
		internal static OwnedCancellation Create() => new(new CancellationTokenSource(), lease: null, ownsSource: true);

		/// <summary>Cancels and releases an existing request source instead of a private one.</summary>
		/// <param name="lease">The request lease. The caller has already armed it.</param>
		/// <returns>The cancellation owner.</returns>
		internal static OwnedCancellation Adopt(InboundRequestCancellation lease) => new(lease.Source, lease, ownsSource: false);

		/// <summary>
		/// Marks the prefetch thread that is about to call <see cref="IAsyncEnumerable{T}.GetAsyncEnumerator"/>.
		/// </summary>
		/// <remarks>
		/// A cancel queued from that call waits until <see cref="CompleteStartingEnumerator"/> unless it is running
		/// on this same thread. Waiting on the start thread would deadlock: that thread has not returned from
		/// <see cref="IAsyncEnumerable{T}.GetAsyncEnumerator"/> yet. A queued cancel that instead ran before the
		/// enumerator was visible would cancel the compiler-linked source with no sentinel.
		/// </remarks>
		internal void BeginStartingEnumerator()
			=> Volatile.Write(ref this.enumeratorStartThreadId, Environment.CurrentManagedThreadId);

		/// <summary>Lets a queued cancel proceed once the enumerator start attempt has finished.</summary>
		internal void CompleteStartingEnumerator()
		{
			lock (this.gate)
			{
				if (this.enumeratorObserved)
				{
					return;
				}

				this.enumeratorObserved = true;
				Volatile.Write(ref this.enumeratorStartThreadId, 0);
				Monitor.PulseAll(this.gate);
			}
		}

		/// <summary>Queues cancellation so the caller's stack, including connection shutdown, is not blocked by iterator callbacks.</summary>
		internal void CancelFromLinkedToken()
		{
			lock (this.gate)
			{
				if (this.released || this.cancelScheduled)
				{
					return;
				}

				this.cancelScheduled = true;
				this.pendingCancels++;
			}

			// The pool, not a dedicated thread: disposal awaits the signal and does not occupy a worker while it waits.
			// If the pool rejects the item, run it here so a waiter cannot hang. Callbacks may then run on this caller.
			try
			{
				ThreadPool.QueueUserWorkItem(static state => ((OwnedCancellation)state!).CancelCore(), this);
			}
			catch (NotSupportedException)
			{
				this.CancelCore();
			}
		}

		/// <summary>
		/// Records the linked source a compiler-generated async iterator created while starting <paramref name="enumerator"/>.
		/// </summary>
		/// <param name="enumerator">The enumerator that was just started with <see cref="Token"/>.</param>
		/// <remarks>
		/// The C# compiler stores that source in a private field named <c>&lt;&gt;x__combinedTokens</c> only when the
		/// iterator captured one cancelable token and was started with a different one. The iterator's
		/// <see langword="finally"/> block reads the linked token. NativeAOT can trim the field from reflection;
		/// disposal then waits on <see cref="Token"/>, whose wait handle is signaled before the compiler link runs.
		/// </remarks>
		internal void ObserveStartedEnumerator(object enumerator)
		{
			CancellationTokenSource? linked = TryGetCompilerLinkedSource(enumerator);
			if (linked is null || ReferenceEquals(linked, this.source))
			{
				return;
			}

			bool queueCatchUp;
			lock (this.gate)
			{
				Volatile.Write(ref this.compilerLinked, linked);

				// Cancellation may already be queued or finished from inside GetAsyncEnumerator, before this
				// source was visible. Catch up off this stack: a callback waiting for finally would deadlock
				// prefetch if it ran here, because disposal has not started.
				queueCatchUp = this.cancelScheduled || this.IsCanceled();
				if (queueCatchUp)
				{
					this.pendingCancels++;
				}
			}

			if (!queueCatchUp)
			{
				return;
			}

			try
			{
				ThreadPool.QueueUserWorkItem(static state => ((OwnedCancellation)state!).CancelLinkedCatchUp(), this);
			}
			catch (NotSupportedException)
			{
				this.CancelLinkedCatchUp();
			}
		}

		/// <summary>
		/// Completes when the token the iterator observes is canceled, or immediately when cancellation was not requested.
		/// </summary>
		/// <returns>A task that completes once that token is canceled, without waiting for its callbacks.</returns>
		/// <remarks>
		/// The runtime sets <see cref="CancellationToken.IsCancellationRequested"/> and signals
		/// <see cref="CancellationToken.WaitHandle"/> before it snapshots callback registrations.
		/// Disposing the source in that window drops callbacks that have not been snapshotted, so a linked
		/// source is not treated as signaled until a sentinel registered immediately before
		/// <see cref="CancellationTokenSource.Cancel()"/> has been entered. That sentinel runs first and returns
		/// before callbacks that can block on disposal. Waiting for those callbacks to finish would deadlock.
		/// Waiting only for the prefetch wait handle lets an earlier callback hold that list while disposal drops the link.
		/// A disposed linked source ends this wait. Falling back to the prefetch token can hang, because a linked
		/// callback may still be waiting for disposal and the prefetch source is canceled only after that callback returns.
		/// A callback that blocks on <see cref="JsonRpc.Completion"/> still runs off the shutdown path because
		/// cancellation itself is queued.
		/// </remarks>
		internal ValueTask WaitUntilSignaledAsync()
		{
			if (!this.TryGetObservedToken(out CancellationToken observed))
			{
				// A second dispose runs after the source was released. There is nothing left to wait for.
				return default;
			}

			bool linked = Volatile.Read(ref this.compilerLinked) is not null;
			TaskCompletionSource<bool>? waiter = null;
			lock (this.gate)
			{
				if (this.published || this.released)
				{
					return default;
				}

				if (this.TryConsumeObservedSignal(linked, observed))
				{
					return default;
				}

				if (!this.cancelScheduled && !this.IsCanceled())
				{
					return default;
				}

				this.signaled ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				waiter = this.signaled;
			}

			// A sentinel exists only for a cancel this owner queued after the linked source was visible.
			// An adopted request source is canceled directly, and its compiler-link callback is what flips
			// the linked token. Waiting on that token's handle is what completes this waiter.
			if (!(linked && this.SentinelWillPublish()))
			{
				this.ArmWait(observed);
			}

			return new ValueTask(waiter.Task);
		}

		/// <summary>
		/// Drops the wait registration before the enumerator is disposed.
		/// A compiler iterator disposes its linked source from <see cref="IAsyncDisposable.DisposeAsync"/>,
		/// and that source owns the handle being waited on.
		/// </summary>
		internal void DetachWait() => this.TakeWaitRegistration()?.Unregister(null);

		/// <summary>
		/// Releases the source. An in-flight cancel, including compiler-linked callbacks that were queued
		/// off this thread, disposes the source only after those callbacks return. Iterator disposal does not
		/// wait for them, so a callback can block on <see langword="finally"/> and still read this source.
		/// </summary>
		internal void Release()
		{
			bool releaseNow = false;
			lock (this.gate)
			{
				if (this.released)
				{
					return;
				}

				if (this.pendingCancels > 0 || (this.cancelScheduled && !this.cancelFinished))
				{
					this.disposeRequested = true;
					return;
				}

				this.released = true;
				releaseNow = true;
				Monitor.PulseAll(this.gate);
			}

			if (releaseNow)
			{
				this.DisposeSource();
			}
		}

		private static bool TryReadToken(CancellationTokenSource source, out CancellationToken token)
		{
			try
			{
				token = source.Token;
				return true;
			}
			catch (ObjectDisposedException)
			{
				// Disposal can overlap a second DisposeAsync after the source has already been released.
				token = default;
				return false;
			}
		}

		private static bool IsCancellationRequested(CancellationToken token)
		{
			try
			{
				return token.IsCancellationRequested;
			}
			catch (ObjectDisposedException)
			{
				return true;
			}
		}

		/// <summary>Reads <c>&lt;&gt;x__combinedTokens</c> from a compiler-generated async iterator, when reflection can see it.</summary>
		/// <param name="enumerator">The started enumerator.</param>
		/// <returns>The linked source, or <see langword="null"/> when the iterator did not create one or the field is not visible.</returns>
#if NET
		[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Best-effort lookup of the C# compiler's <>x__combinedTokens field. When reflection metadata is unavailable, disposal waits on the prefetch token.")]
		[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort lookup of the C# compiler's <>x__combinedTokens field. When reflection metadata is unavailable, disposal waits on the prefetch token.")]
#endif
		private static CancellationTokenSource? TryGetCompilerLinkedSource(object enumerator)
		{
			try
			{
				FieldInfo? field = enumerator.GetType().GetField(
					"<>x__combinedTokens",
					BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
				return field?.GetValue(enumerator) as CancellationTokenSource;
			}
			catch (Exception ex) when (ex is NotSupportedException or FieldAccessException or TargetException or ArgumentException)
			{
				return null;
			}
		}

		/// <summary>
		/// Publishes the disposal signal when it is already safe to dispose, without waiting.
		/// </summary>
		/// <param name="linked">Whether the iterator observes a compiler-linked source.</param>
		/// <param name="observed">The token the iterator observes.</param>
		/// <returns><see langword="true"/> when the caller can return without waiting.</returns>
		/// <remarks>The caller holds <see cref="gate"/>.</remarks>
		private bool TryConsumeObservedSignal(bool linked, CancellationToken observed)
		{
			if (linked)
			{
				if (this.linkedCallbacksEntered is { IsSet: true })
				{
					this.published = true;
					return true;
				}

				// The iterator's own token can cancel the linked source before this owner queues a cancel.
				// There is no sentinel to wait for in that case.
				if (!this.cancelScheduled && IsCancellationRequested(observed))
				{
					this.published = true;
					return true;
				}

				return false;
			}

			if (IsCancellationRequested(observed))
			{
				this.published = true;
				return true;
			}

			return false;
		}

		/// <summary>
		/// Determines whether the linked-token wait handle must not publish the disposal signal.
		/// </summary>
		/// <returns>
		/// <see langword="true"/> when this owner has queued cancellation of a compiler-linked source and the
		/// sentinel has not yet been entered. That wait handle is set before callbacks are snapshotted.
		/// </returns>
		private bool SentinelWillPublish()
		{
#if NETFRAMEWORK
			return false;
#elif NET
			return this.SentinelWillPublishCore();
#else
			return LinkedCallbacksRunStrictlyFirst && this.SentinelWillPublishCore();
#endif
		}

#if !NETFRAMEWORK
		private bool SentinelWillPublishCore()
		{
			lock (this.gate)
			{
				return this.cancelScheduled
					&& Volatile.Read(ref this.compilerLinked) is not null
					&& this.linkedCallbacksEntered is not { IsSet: true };
			}
		}
#endif

		/// <summary>
		/// Determines whether a linked sentinel is armed and has not been entered.
		/// </summary>
		/// <returns><see langword="true"/> when disposal must not proceed from a later publish.</returns>
		private bool LinkedSentinelPending()
		{
#if NETFRAMEWORK
			return false;
#elif NET
			return this.LinkedSentinelPendingCore();
#else
			return LinkedCallbacksRunStrictlyFirst && this.LinkedSentinelPendingCore();
#endif
		}

#if !NETFRAMEWORK
		private bool LinkedSentinelPendingCore()
		{
			lock (this.gate)
			{
				return this.linkedCallbacksEntered is { IsSet: false };
			}
		}
#endif

		/// <summary>Blocks until the enumerator start attempt has finished, unless this is that start's thread.</summary>
		private void WaitUntilEnumeratorObserved()
		{
			if (Environment.CurrentManagedThreadId == Volatile.Read(ref this.enumeratorStartThreadId))
			{
				return;
			}

			lock (this.gate)
			{
				while (!this.enumeratorObserved && !this.released)
				{
					Monitor.Wait(this.gate);
				}
			}
		}

		private void CancelCore()
		{
			// GetAsyncEnumerator may have queued this before the compiler-linked source was visible.
			// Canceling the parent now would cancel that source with no sentinel, and disposal could drop its callbacks.
			// A start that blocks on this token cannot be resumed until Cancel runs, so this wait and that start
			// can stick. Delivering Cancel first reopens the dropped-callback race this wait exists to close.
			this.WaitUntilEnumeratorObserved();

			// The compiler link is one of this source's callbacks. Set the linked flag first so a callback
			// registered ahead of that link cannot keep the iterator's token uncanceled until disposal drops it.
			// Do not run the linked callbacks on this thread. One of them can wait for finally while finally
			// waits for this source, and joining those callbacks would leave both waits stuck.
			this.SignalCompilerLinkedToken();
			try
			{
#pragma warning disable VSTHRD103 // CancelAsync is unavailable on all target frameworks.
				this.source.Cancel();
#pragma warning restore VSTHRD103
			}
			catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
			{
				// The source may already have been released, or a callback may have thrown after cancellation was signaled.
			}
			finally
			{
				// The sentinel publishes once callbacks are snapshotted. Publishing here while that sentinel
				// is armed and has not been entered would let disposal drop registrations that have not been taken.
				if (!this.LinkedSentinelPending())
				{
					this.PublishSignaled();
				}

				this.CompleteCancel();
			}
		}

		/// <summary>
		/// Cancels a compiler-linked source discovered after cancellation was already queued.
		/// Runs off the prefetch stack so a callback can block on disposal.
		/// </summary>
		private void CancelLinkedCatchUp()
		{
			try
			{
				this.SignalCompilerLinkedToken();
			}
			finally
			{
				this.CompleteCancel();
			}
		}

		/// <summary>Drops one in-flight cancel and releases the source when none remain.</summary>
		private void CompleteCancel()
		{
			bool releaseNow = false;
			lock (this.gate)
			{
				this.pendingCancels--;
				if (this.pendingCancels > 0)
				{
					return;
				}

				this.cancelFinished = true;
				if (this.disposeRequested && !this.released)
				{
					this.released = true;
					releaseNow = true;
					Monitor.PulseAll(this.gate);
				}
			}

			if (releaseNow)
			{
				this.DisposeSource();
			}
		}

		/// <summary>
		/// Sets the compiler-linked cancellation flag without running that source's callbacks on this thread.
		/// </summary>
		/// <remarks>
		/// <see cref="CancellationTokenSource.Cancel()"/> runs callbacks before it returns. A linked callback can
		/// wait for the iterator's <see langword="finally"/> block while that block waits for <see cref="source"/>.
		/// Joining the linked callbacks first leaves both waits stuck. The flag still has to flip before
		/// <see cref="source"/> callbacks run, or an earlier prefetch-token callback can dispose the link
		/// before the iterator observes it.
		/// The linked callbacks are still counted in <see cref="pendingCancels"/> until they return, so
		/// <see cref="Release"/> does not dispose <see cref="source"/> while one of them is reading its token.
		/// That count does not delay <see cref="source"/> cancellation or iterator disposal.
		/// The worker is a dedicated thread. A linked callback may block until the iterator resumes, and the
		/// iterator resumes on the thread pool. Running <see cref="CancellationTokenSource.Cancel()"/> on a pool
		/// thread would hold that thread for the whole callback and could keep the iterator from resuming.
		/// </remarks>
		private void SignalCompilerLinkedToken()
		{
			CancellationTokenSource? linked = Volatile.Read(ref this.compilerLinked);
			if (linked is null || !TryReadToken(linked, out CancellationToken token))
			{
				return;
			}

			if (IsCancellationRequested(token))
			{
				// Already canceled. If this owner armed a sentinel, wait until that callback has been entered.
				// Returning first lets Cancel publish the disposal signal before the snapshot.
				// Framework does not run that sentinel first, so waiting for it deadlocks behind an iterator callback.
#if NETFRAMEWORK
				this.PublishSignaled();
#elif NET
				this.WaitForLinkedSentinel();
#else
				if (LinkedCallbacksRunStrictlyFirst)
				{
					this.WaitForLinkedSentinel();
				}
				else
				{
					this.PublishSignaled();
				}
#endif
				return;
			}

			bool start;
			ManualResetEventSlim flag;
			lock (this.gate)
			{
				if (this.released)
				{
					return;
				}

				if (this.linkedFlag is null)
				{
					this.linkedFlag = new ManualResetEventSlim(false);
					this.pendingCancels++;
					start = true;
				}
				else
				{
					start = false;
				}

				flag = this.linkedFlag;
			}

			if (!start)
			{
				// Another caller is setting the flag. Wait for that, not for its callbacks.
				try
				{
					flag.Wait();
				}
				catch (ObjectDisposedException)
				{
					// Release already dropped the event after the callbacks finished.
				}

				return;
			}

			try
			{
				// A dedicated thread calls Cancel so its callbacks are snapshotted before it invokes them.
				// The runtime sets the token flag before that snapshot, so waiting on the flag lets disposal
				// clear registrations that have not been taken and the callback never starts.
				// This thread waits until the sentinel has been entered, then cancels the prefetch source.
				// The worker keeps the pending count until the callbacks return.
				this.StartLinkedCancelWorker(linked);
			}
			finally
			{
				try
				{
					flag.Set();
				}
				catch (ObjectDisposedException)
				{
					// Release already dropped the event after the callbacks finished.
				}
			}
		}

		/// <summary>
		/// Starts <see cref="CancellationTokenSource.Cancel()"/> on its own thread.
		/// When callbacks are strictly last-registered first, waits until the linked sentinel has been entered.
		/// Otherwise waits until the linked flag is visible, or until the worker finishes because the iterator
		/// disposed that source first. Waiting for the sentinel instead can sit behind an iterator callback
		/// that itself waits for the prefetch token.
		/// </summary>
		/// <param name="linked">The compiler-linked source.</param>
		private void StartLinkedCancelWorker(CancellationTokenSource linked)
		{
			LinkedCancelWork work = new(this, linked);
			try
			{
				// A pool work item can block inside a user callback for as long as the iterator takes to resume.
				// That resume itself needs a pool thread, so the callback has to run somewhere else.
				Thread thread = new(static state => ((LinkedCancelWork)state!).Run())
				{
					IsBackground = true,
				};
				thread.Start(work);
			}
			catch (Exception ex) when (ex is NotSupportedException or OutOfMemoryException or ThreadStartException)
			{
				try
				{
					ThreadPool.QueueUserWorkItem(static state => ((LinkedCancelWork)state!).Run(), work);
				}
				catch (Exception fallbackEx) when (fallbackEx is NotSupportedException or OutOfMemoryException)
				{
					// The worker never started, so nothing else will drop the pending count or publish the sentinel.
					this.NoteLinkedCallbacksEntered();
					this.CompleteCancel();
					throw;
				}
			}

#if NETFRAMEWORK
			this.WaitUntilLinkedFlag(linked, work);
#elif NET
			work.WaitUntilCallbacksEntered();
#else
			if (LinkedCallbacksRunStrictlyFirst)
			{
				work.WaitUntilCallbacksEntered();
			}
			else
			{
				this.WaitUntilLinkedFlag(linked, work);
			}
#endif
		}

#if !NETFRAMEWORK
		/// <summary>Blocks until an armed linked sentinel has been entered.</summary>
		private void WaitForLinkedSentinel()
		{
			ManualResetEventSlim? entered;
			lock (this.gate)
			{
				entered = this.linkedCallbacksEntered;
			}

			if (entered is null)
			{
				this.PublishSignaled();
				return;
			}

			try
			{
				entered.Wait();
			}
			catch (ObjectDisposedException)
			{
				// Release already dropped the event after the callbacks finished.
			}
		}
#endif

#if !NET
		/// <summary>
		/// Blocks until the linked token's flag is visible, or the cancel worker has finished without setting it.
		/// Does not wait for linked callbacks.
		/// </summary>
		/// <param name="linked">The compiler-linked source.</param>
		/// <param name="work">The worker calling <see cref="CancellationTokenSource.Cancel()"/>.</param>
		private void WaitUntilLinkedFlag(CancellationTokenSource linked, LinkedCancelWork work)
		{
			if (!TryReadToken(linked, out CancellationToken token) || IsCancellationRequested(token))
			{
				return;
			}

			// The flag is set before callbacks run. Waiting for the sentinel instead can sit behind
			// an iterator callback that itself waits for this prefetch token.
			// Natural completion disposes the linked source without setting that flag. On Framework,
			// disposal closes the wait handle and does not wake a thread already inside the wait, so the
			// worker's finished event has to be an alternative: Cancel throws and Run still signals it.
			work.WaitUntilFlagOrFinished(token);
		}
#endif

		private bool TryGetObservedToken(out CancellationToken observed)
		{
			CancellationTokenSource? linked = Volatile.Read(ref this.compilerLinked);
			if (linked is not null)
			{
				if (TryReadToken(linked, out observed))
				{
					return true;
				}

				// The linked source was disposed. Its wait handle does not wake waiters. Waiting on the
				// prefetch token instead outlives the source the iterator was actually observing.
				observed = default;
				return false;
			}

			return TryReadToken(this.source, out observed);
		}

		private void ArmWait(CancellationToken token)
		{
			if (Interlocked.Exchange(ref this.waitArmed, 1) != 0)
			{
				return;
			}

			if (IsCancellationRequested(token))
			{
				this.PublishFromWaitHandle();
				return;
			}

			try
			{
				RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
					token.WaitHandle,
					static (state, timedOut) => ((OwnedCancellation)state!).PublishFromWaitHandle(),
					this,
					Timeout.Infinite,
					executeOnlyOnce: true);

				bool unregister = false;
				lock (this.gate)
				{
					if (this.published || this.released)
					{
						unregister = true;
					}
					else
					{
						this.waitRegistration = registration;
					}
				}

				if (unregister)
				{
					registration.Unregister(null);
				}

				// Cancellation can win the race between the check above and the registration.
				if (IsCancellationRequested(token))
				{
					this.PublishFromWaitHandle();
				}
			}
			catch (NotSupportedException)
			{
				if (IsCancellationRequested(token))
				{
					this.PublishFromWaitHandle();
				}
			}
			catch (ObjectDisposedException)
			{
				// The compiler source was disposed before its handle could be waited on.
				this.PublishSignaled();
			}
		}

		/// <summary>
		/// Registers the callback that marks the compiler-linked source safe to dispose.
		/// </summary>
		/// <param name="linked">The compiler-linked source about to be canceled.</param>
		private void ArmLinkedCallbackSentinel(CancellationTokenSource linked)
		{
			ManualResetEventSlim entered = new(false);
			bool register;
			lock (this.gate)
			{
				register = this.linkedCallbacksEntered is null;
				if (register)
				{
					this.linkedCallbacksEntered = entered;
					Monitor.PulseAll(this.gate);
				}
			}

			if (!register)
			{
				entered.Dispose();
				return;
			}

			try
			{
				this.linkedSentinel = linked.Token.Register(
					static state => ((OwnedCancellation)state!).NoteLinkedCallbacksEntered(),
					this,
					useSynchronizationContext: false);
			}
			catch (ObjectDisposedException)
			{
				this.NoteLinkedCallbacksEntered();
			}
		}

		/// <summary>Records that linked callbacks have been snapshotted and unblocks disposal.</summary>
		private void NoteLinkedCallbacksEntered()
		{
			ManualResetEventSlim? entered;
			lock (this.gate)
			{
				entered = this.linkedCallbacksEntered;
				Monitor.PulseAll(this.gate);
			}

			if (entered is not null)
			{
				try
				{
					entered.Set();
				}
				catch (ObjectDisposedException)
				{
					// Release already dropped the event.
				}
			}

			this.PublishSignaled();
		}

		/// <summary>
		/// Publishes from the observed token's wait handle unless a linked sentinel still has to run.
		/// That handle is set before callbacks are snapshotted.
		/// </summary>
		private void PublishFromWaitHandle()
		{
			if (this.SentinelWillPublish())
			{
				return;
			}

			this.PublishSignaled();
		}

		/// <summary>Releases disposal waiters once cancellation is safe to observe, without waiting for later callbacks.</summary>
		private void PublishSignaled()
		{
			TaskCompletionSource<bool>? waiter;
			lock (this.gate)
			{
				if (this.published)
				{
					return;
				}

				this.published = true;
				waiter = this.signaled;
			}

			waiter?.TrySetResult(true);
		}

		private bool IsCanceled()
		{
			try
			{
				return this.source.IsCancellationRequested;
			}
			catch (ObjectDisposedException)
			{
				return true;
			}
		}

		private RegisteredWaitHandle? TakeWaitRegistration()
		{
			lock (this.gate)
			{
				RegisteredWaitHandle? registration = this.waitRegistration;
				this.waitRegistration = null;
				return registration;
			}
		}

		private void DisposeSource()
		{
			this.TakeWaitRegistration()?.Unregister(null);
			CancellationTokenRegistration sentinel;
			ManualResetEventSlim? entered;
			ManualResetEventSlim? flag;
			lock (this.gate)
			{
				sentinel = this.linkedSentinel;
				this.linkedSentinel = default;
				entered = this.linkedCallbacksEntered;
				this.linkedCallbacksEntered = null;
				flag = this.linkedFlag;
				this.linkedFlag = null;
			}

#pragma warning disable VSTHRD103 // Unregistering a cancellation callback is synchronous.
			sentinel.Dispose();
#pragma warning restore VSTHRD103
			entered?.Dispose();
			flag?.Dispose();
			if (this.lease is not null)
			{
				this.lease.Release();
			}
			else if (this.ownsSource)
			{
				this.source.Dispose();
			}
		}

		/// <summary>Runs <see cref="CancellationTokenSource.Cancel()"/> off the caller and wakes that caller when the flag is set or the attempt ends.</summary>
		private sealed class LinkedCancelWork
		{
			private readonly OwnedCancellation owner;
			private readonly CancellationTokenSource linked;
			private readonly ManualResetEvent finished = new(false);

			internal LinkedCancelWork(OwnedCancellation owner, CancellationTokenSource linked)
			{
				this.owner = owner;
				this.linked = linked;
			}

			internal void Run()
			{
				try
				{
					// Register after every iterator callback that already exists and immediately before Cancel,
					// so this sentinel is snapshotted with them and runs first. The token flag is visible earlier.
					this.owner.ArmLinkedCallbackSentinel(this.linked);
#pragma warning disable VSTHRD103 // Cancel is synchronous so callbacks are snapshotted before iterator disposal.
					this.linked.Cancel();
#pragma warning restore VSTHRD103
				}
				catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
				{
					// Already disposed, or a callback threw after the flag was set.
				}
				finally
				{
					// Cancel can return without running the sentinel when the iterator disposes the linked
					// source after the flag is set and before registrations are snapshotted. Waiters block
					// on the sentinel event once it exists, so leaving Run must set that event too.
					this.owner.NoteLinkedCallbacksEntered();
					try
					{
						this.finished.Set();
					}
					catch (ObjectDisposedException)
					{
						// The waiter already observed the flag and released this event.
					}

					lock (this.owner.gate)
					{
						Monitor.PulseAll(this.owner.gate);
					}

					// Callbacks have returned. The owned source can be disposed now, and not before.
					this.owner.CompleteCancel();
					this.finished.Dispose();
				}
			}

#if !NET
			/// <summary>
			/// Blocks until <paramref name="token"/> is signaled or <see cref="Run"/> has finished.
			/// </summary>
			/// <param name="token">The linked token. Its wait handle is signaled before callbacks run.</param>
			/// <remarks>
			/// <see cref="Run"/> disposes <see cref="finished"/> after signaling it. A dispose that wins that race
			/// throws, and that is still an end to the wait: the worker has already left <see cref="CancellationTokenSource.Cancel()"/>.
			/// </remarks>
			internal void WaitUntilFlagOrFinished(CancellationToken token)
			{
				try
				{
					if (!IsCancellationRequested(token))
					{
						WaitHandle.WaitAny(new WaitHandle[] { token.WaitHandle, this.finished });
					}
				}
				catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or AbandonedMutexException)
				{
					// The linked source was disposed, or closing its handle failed the wait.
					// Run still signals finished when Cancel does not set the flag.
				}
			}
#endif

			/// <summary>Blocks until the linked sentinel has been entered or <see cref="Run"/> has finished without one.</summary>
			internal void WaitUntilCallbacksEntered()
			{
				bool Finished()
				{
					try
					{
						return this.finished.WaitOne(0);
					}
					catch (ObjectDisposedException)
					{
						return true;
					}
				}

				ManualResetEventSlim? entered;
				lock (this.owner.gate)
				{
					while (this.owner.linkedCallbacksEntered is null && !Finished())
					{
						Monitor.Wait(this.owner.gate);
					}

					entered = this.owner.linkedCallbacksEntered;
				}

				if (entered is null)
				{
					return;
				}

				try
				{
					entered.Wait();
				}
				catch (ObjectDisposedException)
				{
					// Release already dropped the event after the callbacks finished.
				}
			}
		}
	}
}
