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
				this.startedEnumerator = this.inner.GetAsyncEnumerator(this.enumerationCancellation.Token);

				// When the iterator captured a different token, the compiler observes a linked source.
				// Remember it before any await so cancellation can reach that source ahead of prefetch-token callbacks.
				this.enumerationCancellation.ObserveStartedEnumerator(this.startedEnumerator);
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
				// The linked flag is also too early: Core sets it before it takes the callback list, and
				// disposing the iterator in that window clears the list and drops the callbacks.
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
		private readonly CancellationTokenSource source;
		private readonly InboundRequestCancellation? lease;
		private readonly bool ownsSource;
		private readonly object gate = new();
		private Action? beforeRequestCancel;
		private CancellationTokenSource? compilerLinked;
		private RegisteredWaitHandle? waitRegistration;
		private TaskCompletionSource<bool>? signaled;
		private ManualResetEventSlim? linkedFlag;
		private LinkedRegistrationList.Snapshot linkedSnapshot;
		private TaskCompletionSource<bool>? linkedCaptureWaiter;
		private bool published;
		private bool linkedRegistrationsCaptured;
		private bool linkedHandoffObserved;
		private bool cancelScheduled;
		private bool cancelFinished;
		private int pendingCancels;
		private bool disposeRequested;
		private bool released;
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
		internal static OwnedCancellation Adopt(InboundRequestCancellation lease)
		{
			OwnedCancellation owner = new(lease.Source, lease, ownsSource: false);
			owner.AttachToRequestCancel();
			return owner;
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

			// A snapshot taken before the first callback is registered can be empty. A later waiter
			// would then adopt a replacement list installed after Cancel detached the original.
			// The seed gives the capture a list instance to track. It is a no-op and stays registered
			// until cancellation runs it.
			// The seed itself can install a replacement if captured-token cancellation detaches the
			// original list while Register is in progress. A capture after that race is not the list
			// Cancel takes, and no later Cancel removes the replacement.
			// Capture before sampling the flag. A clear flag after the capture means this list was
			// still the installed identity. Sampling first leaves a window where cancellation detaches
			// the original and a racing Register installs a replacement that a later capture would trust.
			LinkedRegistrationList.Snapshot beforeSeed = LinkedRegistrationList.Capture(linked);
			bool canceledBefore = !LinkedRegistrationList.TryReadCancellation(linked, out bool beforeFlag) || beforeFlag;
			LinkedRegistrationList.Snapshot afterSeed = beforeSeed;
			bool canceledAfter = canceledBefore;
			if (!canceledBefore)
			{
				try
				{
					linked.Token.Register(static () => { });
				}
				catch (ObjectDisposedException)
				{
					// The iterator disposed the linked source before it could be observed.
				}

				afterSeed = LinkedRegistrationList.Capture(linked);
				canceledAfter = !LinkedRegistrationList.TryReadCancellation(linked, out bool afterFlag) || afterFlag;
			}

			if (!canceledBefore && !canceledAfter && afterSeed.Readable)
			{
				// The flag stayed clear across the seed, so this list is the one Cancel will take.
				this.linkedSnapshot = afterSeed.AsVerified();
			}
			else if (!canceledBefore && beforeSeed.Readable && beforeSeed.List is not null)
			{
				// The flag was clear immediately after this capture, so the list is the pre-cancel
				// identity even if cancellation started during the seed and a replacement followed.
				this.linkedSnapshot = beforeSeed.AsVerified();
			}
			else
			{
				// Cancellation started before a non-empty list was recorded. The list installed now
				// may be a replacement, so later waiters must not treat it as the handoff identity.
				this.linkedSnapshot = new LinkedRegistrationList.Snapshot(afterSeed.Readable, list: null, verified: false);
			}

			// A canceled source whose registration field is already empty has taken its list, or never
			// had one. A replacement installed after that handoff stays in the field and has no callbacks
			// left for Cancel to invoke. Remember either observation before a later waiter treats that
			// replacement as the list Cancel still has to take.
			if (canceledBefore || canceledAfter)
			{
				object? observedList = this.linkedSnapshot.List;
				if (LinkedRegistrationList.HasHandedOff(linked, this.linkedSnapshot, ref observedList))
				{
					Volatile.Write(ref this.linkedHandoffObserved, true);
				}
			}

			// Publish before reading the cancel flag. The adopted-request hook reads this field and, on a miss,
			// cancels the request source. HasCancelStarted is set before that hook runs. Writing the field
			// first and then reading the flag means one of the two sides observes the other.
			Interlocked.Exchange(ref this.compilerLinked, linked);

			bool catchUp;
			lock (this.gate)
			{
				// Cancellation may already be in progress from inside GetAsyncEnumerator, before this source
				// was visible. The request flag can still be clear: the hook signals this link before
				// CancellationTokenSource.Cancel(). A request callback registered after the compiler link
				// would otherwise run first and could block that link until finally.
				catchUp = this.cancelScheduled || this.IsCanceled() || this.lease is { HasCancelStarted: true };
				if (catchUp)
				{
					this.pendingCancels++;
				}
			}

			if (catchUp)
			{
				this.CancelLinkedCatchUp();
			}
		}

		/// <summary>
		/// Completes when the token the iterator observes is canceled, or immediately when cancellation was not requested.
		/// </summary>
		/// <returns>A task that completes once that token is canceled, without waiting for its callbacks.</returns>
		/// <remarks>
		/// The runtime signals <see cref="CancellationToken.WaitHandle"/> before it runs callbacks on that token,
		/// so a callback can block on disposal. When the compiler linked the prefetch token with the token the
		/// iterator captured, the iterator observes the linked token. <see cref="CancelCore"/> sets that linked
		/// flag before prefetch-token callbacks run, without waiting for the linked callbacks themselves.
		/// Waiting only for the prefetch wait handle lets an earlier callback hold that list while disposal drops the link.
		/// The linked flag is not enough either. Core sets <see cref="CancellationToken.IsCancellationRequested"/>
		/// and the wait handle before <see cref="CancellationTokenSource.Cancel()"/> takes the registration list.
		/// Iterator disposal releases that linked source, and a dispose in that window clears the list so the
		/// callbacks never run. This wait therefore ends only after the linked cancel has taken the list.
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

			TaskCompletionSource<bool>? waiter = null;
			bool waitForLinkedCapture = Volatile.Read(ref this.compilerLinked) is not null;
			lock (this.gate)
			{
				if (this.released)
				{
					return default;
				}

				if (waitForLinkedCapture)
				{
					// The flag can already be set while the registration list is still installed.
					// Returning here lets DisposeAsync drop callbacks that Cancel has not taken yet.
					// An adopted request cancels through SignalLinkedBeforeRequestCallbacks and does not
					// set cancelScheduled. HasCancelStarted covers that path. A linked cancel already
					// in progress has installed linkedFlag.
					bool cancelPending = this.cancelScheduled || this.linkedFlag is not null || this.lease is { HasCancelStarted: true };
					if (this.linkedRegistrationsCaptured || !cancelPending)
					{
						return default;
					}

					this.linkedCaptureWaiter ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					return new ValueTask(this.linkedCaptureWaiter.Task);
				}

				if (this.published)
				{
					return default;
				}

				if (IsCancellationRequested(observed))
				{
					this.published = true;
					return default;
				}

				if (!this.cancelScheduled)
				{
					return default;
				}

				this.signaled ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				waiter = this.signaled;
			}

			this.ArmWait(observed);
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

		private void CancelCore()
		{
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
				// The wait handle is what unblocks disposal. Publishing here only covers a waiter that raced
				// ahead of the flag; it does not make disposal depend on callback order.
				this.PublishSignaled();
				this.CompleteCancel();
			}
		}

		/// <summary>
		/// Cancels a compiler-linked source discovered after cancellation of <see cref="source"/> has already begun.
		/// Linked callbacks run off this stack, so one of them can block until disposal.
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
		/// Joining the linked callbacks first leaves both waits stuck. The caller waits until the registration
		/// list is no longer stored on the source, which is later than the token flag on Core. Returning at the
		/// flag lets disposal clear that list and drop the callbacks. A callback registered after an earlier one
		/// runs first on Core and may wait for <see cref="source"/>, so this wait does not use callback order.
		/// The flag still has to be visible before <see cref="source"/> callbacks run, or an earlier
		/// prefetch-token callback can dispose the link before the iterator observes it.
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
				this.MarkLinkedRegistrationsCaptured();
				return;
			}

			if (IsCancellationRequested(token))
			{
				// The flag is set before the list is taken. Returning here would let disposal
				// clear that list while Cancel is still between those two steps.
				this.WaitUntilLinkedRegistrationsReleased(linked);
				this.MarkLinkedRegistrationsCaptured();
				return;
			}

			bool start;
			ManualResetEventSlim flag;
			lock (this.gate)
			{
				if (this.released)
				{
					this.MarkLinkedRegistrationsCaptured();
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

				this.MarkLinkedRegistrationsCaptured();
				return;
			}

			try
			{
				// A dedicated thread calls Cancel. This thread waits until that call has taken the registration
				// list, not until the callbacks return: one of them can block on the prefetch token.
				// Waiting only for the token flag is too early. Core signals the flag before it takes the list,
				// and disposal in that window drops the callbacks.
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

				this.MarkLinkedRegistrationsCaptured();
			}
		}

		/// <summary>Releases disposal waiters once the linked cancel has taken the registration list.</summary>
		private void MarkLinkedRegistrationsCaptured()
		{
			TaskCompletionSource<bool>? waiter;
			lock (this.gate)
			{
				if (this.linkedRegistrationsCaptured)
				{
					return;
				}

				this.linkedRegistrationsCaptured = true;
				waiter = this.linkedCaptureWaiter;
			}

			waiter?.TrySetResult(true);
		}

		/// <summary>
		/// Blocks until <paramref name="linked"/> no longer owns its registration list, or the source is disposed.
		/// </summary>
		/// <param name="linked">The compiler-linked source whose cancellation has already been requested.</param>
		/// <remarks>
		/// Used when the linked flag is already set. The list can still be installed until
		/// <see cref="CancellationTokenSource.Cancel()"/> takes it, and iterator disposal must not run before that.
		/// </remarks>
		private void WaitUntilLinkedRegistrationsReleased(CancellationTokenSource linked)
		{
			if (Volatile.Read(ref this.linkedHandoffObserved))
			{
				return;
			}

			LinkedRegistrationList.Snapshot snapshot = this.linkedSnapshot.Readable
				? this.linkedSnapshot
				: LinkedRegistrationList.Capture(linked);
			object? list = snapshot.List;
			SpinWait spin = default;
			while (!LinkedRegistrationList.HasHandedOff(linked, snapshot, ref list))
			{
				spin.SpinOnce();
			}

			Volatile.Write(ref this.linkedHandoffObserved, true);
		}

		/// <summary>Starts <see cref="CancellationTokenSource.Cancel()"/> on its own thread and waits until its registration list has been taken.</summary>
		/// <param name="linked">The compiler-linked source.</param>
		/// <remarks>
		/// On Core, <see cref="CancellationTokenSource.Cancel()"/> signals the wait handle before it takes the
		/// registration list. A dispose that observes only the flag can clear that list and drop callbacks.
		/// The .NET Framework cancel path used here clears that list before it signals the wait handle.
		/// The list installed before cancellation is remembered here.
		/// <see cref="CancellationToken.Register(Action)"/> can install a different list after that one is detached,
		/// so a null field is not the signal. This method returns once the remembered list is no longer the field
		/// and the wait handle is signaled, without waiting for a callback. A callback on that list may block
		/// on the prefetch token.
		/// </remarks>
		private void StartLinkedCancelWorker(CancellationTokenSource linked)
		{
			// A no-op registration stays until the worker finishes its callbacks. The wait uses the
			// list captured before publication, not a list read after this registration.
			CancellationTokenRegistration seed = default;
			try
			{
				seed = linked.Token.Register(static () => { });
			}
			catch (ObjectDisposedException)
			{
				// The source was disposed before the list could be seeded.
			}

			// Reuse the list captured before publication. Cancellation can start after the flag check
			// and a racing Register can install a replacement before this method runs. A fresh capture
			// would track that replacement, and the losing Cancel never detaches it.
			LinkedRegistrationList.Snapshot snapshot = this.linkedSnapshot.Readable || !this.linkedSnapshot.Verified
				? this.linkedSnapshot
				: LinkedRegistrationList.Capture(linked);
			LinkedCancelWork work = new(this, linked, seed);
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
					// The worker never started, so nothing else will drop the pending count or release the seed.
					seed.Dispose();
					this.CompleteCancel();
					throw;
				}
			}

			// The worker disposes the seed after its callbacks return. Dispose waits for a matching
			// callback ID, and on .NET Core 3.1 and .NET 5 those IDs are partition-local. Disposing
			// here can wait for a different callback that is itself waiting for the prefetch token,
			// and that token is canceled only after this method returns.
			work.WaitUntilListTaken(snapshot);
		}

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
				this.PublishSignaled();
				return;
			}

			try
			{
				RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
					token.WaitHandle,
					static (state, timedOut) => ((OwnedCancellation)state!).PublishSignaled(),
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
					this.PublishSignaled();
				}
			}
			catch (NotSupportedException)
			{
				if (IsCancellationRequested(token))
				{
					this.PublishSignaled();
				}
			}
			catch (ObjectDisposedException)
			{
				// The compiler source was disposed before its handle could be waited on.
				this.PublishSignaled();
			}
		}

		/// <summary>Releases waiters once the token flag is set, without waiting for later callbacks.</summary>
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

		/// <summary>
		/// Cancels the compiler-linked token before an adopted request source runs its own callbacks.
		/// </summary>
		private void AttachToRequestCancel()
		{
			if (this.lease is null)
			{
				return;
			}

			// Keep this instance. A second method-group conversion is not guaranteed to match it in the list.
			this.beforeRequestCancel = this.SignalLinkedBeforeRequestCallbacks;
			this.lease.AttachBeforeCancel(this.beforeRequestCancel);
		}

		/// <summary>Entry point for <see cref="InboundRequestCancellation.AttachBeforeCancel"/>.</summary>
		private void SignalLinkedBeforeRequestCallbacks() => this.SignalCompilerLinkedToken();

		private void DisposeSource()
		{
			this.TakeWaitRegistration()?.Unregister(null);
			ManualResetEventSlim? flag;
			lock (this.gate)
			{
				flag = this.linkedFlag;
				this.linkedFlag = null;
			}

			flag?.Dispose();
			if (this.lease is not null)
			{
				if (this.beforeRequestCancel is not null)
				{
					this.lease.DetachBeforeCancel(this.beforeRequestCancel);
					this.beforeRequestCancel = null;
				}

				this.lease.Release();
			}
			else if (this.ownsSource)
			{
				this.source.Dispose();
			}
		}

		/// <summary>Observes whether a linked source still owns the callback list captured before cancellation.</summary>
		private static class LinkedRegistrationList
		{
			private static readonly object Gate = new();
			private static readonly object NoRegistrations = new();
			private static FieldInfo? registrationsField;
			private static FieldInfo? callbacksField;
			private static FieldInfo? partitionCallbacksField;
			private static int lookupState;

			/// <summary>Reads the registration list before cancellation detaches it.</summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <returns>The list that <see cref="CancellationTokenSource.Cancel()"/> will take, when the field can be read.</returns>
#if NET
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort read of the runtime callback list. When the field is trimmed, the waiter falls back to the linked wait handle.")]
#endif
			internal static Snapshot Capture(CancellationTokenSource linked)
			{
				if (!TryReadList(linked, out object? list))
				{
					return new Snapshot(readable: false, list: null);
				}

				return new Snapshot(readable: true, list);
			}

			/// <summary>
			/// Gets a value indicating whether <paramref name="linked"/> no longer owns <paramref name="list"/>.
			/// </summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <param name="readable">Whether <paramref name="list"/> was read from the runtime field.</param>
			/// <param name="list">The list captured before cancellation. Updated if a list appears after an empty capture.</param>
			/// <returns>
			/// <see langword="true"/> once the wait handle is signaled and <paramref name="list"/> is no longer the field,
			/// or the source has been disposed. A null field and a different list both count.
			/// <see cref="CancellationToken.Register(Action)"/> can install that other list after
			/// <see cref="CancellationTokenSource.Cancel()"/> takes the original, and the new list stays installed.
			/// The .NET Framework cancel path clears the list before it signals the wait handle, so a detached list
			/// alone is too early.
			/// </returns>
#if NET
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort read of the runtime callback list. When the field is trimmed, the waiter falls back to the linked wait handle.")]
#endif
			internal static bool IsTaken(CancellationTokenSource linked, bool readable, ref object? list)
			{
				if (!TryReadCancellation(linked, out bool canceled))
				{
					return true;
				}

				if (!canceled)
				{
					return false;
				}

				if (!readable)
				{
					// No known registration field. Joining callbacks would deadlock a callback that waits
					// for the prefetch token, and nothing public sits between the handle and that join.
					return IsSignaled(linked);
				}

				if (!TryReadList(linked, out object? current))
				{
					// A failed read is not a completed handoff. The worker finishing covers a source that
					// no longer exposes the list.
					return false;
				}

				if (list is null)
				{
					if (current is null)
					{
						// Still empty. The worker finishing covers a source that never grew a list.
						return false;
					}

					list = current;
				}

				if (!ReferenceEquals(current, list))
				{
					// Detached, or replaced by a registration that arrived after the detach.
					// The .NET Framework cancel path clears the registration field before it signals the
					// wait handle. Returning before that signal lets disposal close the handle while a
					// waiter is still armed on it. Waiting for the handle does not join callbacks.
					return IsSignaled(linked);
				}

				// The captured list is still installed, so Cancel has not taken it yet.
				return false;
			}

			/// <summary>
			/// Gets a value indicating whether <paramref name="linked"/> has already released its registration list.
			/// </summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <returns>
			/// <see langword="true"/> when cancellation has taken the list, or the source has been disposed.
			/// A capture that starts after <see cref="CancellationTokenSource.Cancel()"/> can see a null field,
			/// which <see cref="IsTaken"/> does not treat as a completed handoff.
			/// </returns>
#if NET
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort read of the runtime callback list. When the field is trimmed, the waiter falls back to the linked wait handle.")]
#endif
			internal static bool RegistrationsReleased(CancellationTokenSource linked)
			{
				if (!TryReadCancellation(linked, out bool canceled))
				{
					return true;
				}

				if (!canceled)
				{
					return false;
				}

				if (!TryReadList(linked, out object? current))
				{
					// A failed read is not a completed handoff.
					return false;
				}

				// Cancel replaces the field with null when it takes the list. A later registration
				// can install a different list, which IsTaken recognizes when the original instance was captured.
				return current is null && IsSignaled(linked);
			}

			/// <summary>
			/// Gets a value indicating whether the linked cancel has taken the registration list.
			/// </summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <param name="snapshot">The snapshot recorded when the linked source was observed.</param>
			/// <param name="list">The list identity being watched. Updated while an unverified wait searches for the handoff.</param>
			/// <returns><see langword="true"/> when iterator disposal may release the linked source.</returns>
			/// <remarks>
			/// A verified snapshot is the list captured before cancellation. An unverified snapshot means
			/// cancellation started before that list could be recorded, so the list installed afterward
			/// may be a replacement that no later <see cref="CancellationTokenSource.Cancel()"/> detaches.
			/// </remarks>
			internal static bool HasHandedOff(CancellationTokenSource linked, Snapshot snapshot, ref object? list)
			{
				if (snapshot.Verified)
				{
					return IsTaken(linked, snapshot.Readable, ref list) || RegistrationsReleased(linked);
				}

				return UnverifiedHandoffComplete(linked, snapshot.Readable, ref list);
			}

			/// <summary>
			/// Reads whether <paramref name="linked"/> has been canceled.
			/// </summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <param name="canceled">Receives the cancellation flag when the source is still usable.</param>
			/// <returns><see langword="false"/> when <paramref name="linked"/> has been disposed.</returns>
			/// <remarks>
			/// <see cref="CancellationTokenSource.IsCancellationRequested"/> stays false after <see cref="CancellationTokenSource.Dispose()"/>
			/// if cancellation never started. <see cref="CancellationTokenSource.Token"/> throws in that case, which ends the wait.
			/// </remarks>
			internal static bool TryReadCancellation(CancellationTokenSource linked, out bool canceled)
			{
				try
				{
					_ = linked.Token;
					canceled = linked.IsCancellationRequested;
					return true;
				}
				catch (ObjectDisposedException)
				{
					canceled = true;
					return false;
				}
			}

#if NET
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort read of the runtime callback list. When the field is trimmed, the waiter falls back to the linked wait handle.")]
#endif
			private static bool TryReadList(CancellationTokenSource linked, out object? list)
			{
				list = null;
				if (!TryGetRegistrationsField(out FieldInfo? field))
				{
					return false;
				}

				try
				{
					list = field!.GetValue(linked);
					return true;
				}
				catch (Exception ex) when (ex is FieldAccessException or TargetException or NotSupportedException or ArgumentException)
				{
					return false;
				}
			}

			/// <summary>
			/// Reads whether <paramref name="list"/> has no callbacks left for <see cref="CancellationTokenSource.Cancel()"/> to invoke.
			/// </summary>
			/// <param name="list">The registration list currently stored on the linked source.</param>
			/// <param name="empty">Receives whether the callback chain is empty when the chain can be read.</param>
			/// <returns><see langword="true"/> when the callback chain was read.</returns>
#if NET
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort read of the runtime callback chain. The nested registration type is preserved so this field stays readable in trimmed and NativeAOT apps. Partition callback chains are read when that older layout is present.")]
#endif
			private static bool TryReadCallbacksEmpty(object list, out bool empty)
			{
				empty = false;
				try
				{
					if (list is Array partitions)
					{
						// .NET Core 3.1 and .NET 5 store one callback chain on each partition.
						// The array itself has no Callbacks field, and a replacement array stays installed.
						FieldInfo? partitionField = partitionCallbacksField;
						if (partitionField is null)
						{
							return false;
						}

						foreach (object? partition in partitions)
						{
							if (partition is not null && partitionField.GetValue(partition) is not null)
							{
								empty = false;
								return true;
							}
						}

						empty = true;
						return true;
					}

					FieldInfo? field = callbacksField;
					if (field is null)
					{
						return false;
					}

					empty = field.GetValue(list) is null;
					return true;
				}
				catch (Exception ex) when (ex is FieldAccessException or TargetException or NotSupportedException or ArgumentException)
				{
					return false;
				}
			}

#if NET
			// NativeAOT keeps a field looked up on FieldType only when the nested type is preserved.
			// Without Callbacks, an unverified waiter cannot tell a replacement list from the original.
			// .NET Core 3.1 and .NET 5 use _callbackPartitions and CallbackPartition. Those members are
			// absent on current NativeAOT runtimes, so the lookup below finds them only when they exist.
			[System.Diagnostics.CodeAnalysis.DynamicDependency("_registrations", typeof(CancellationTokenSource))]
			[System.Diagnostics.CodeAnalysis.DynamicDependency("Callbacks", "System.Threading.CancellationTokenSource.Registrations", "System.Private.CoreLib")]
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort lookup of the runtime callback list. When the field is trimmed, the waiter falls back to the linked wait handle.")]
#endif
			private static bool TryGetRegistrationsField(out FieldInfo? field)
			{
				int state = Volatile.Read(ref lookupState);
				if (state == 0)
				{
					lock (Gate)
					{
						if (lookupState == 0)
						{
							// These runtimes detach the registration object during Cancel, so the waiter can
							// return before callbacks run. Older runtimes leave the callback list installed
							// until Dispose. Waiting for that list to change joins Cancel, and a callback
							// that waits for the prefetch token then deadlocks. Those runtimes use the
							// wait-handle fallback instead.
							registrationsField = typeof(CancellationTokenSource).GetField("_registrations", BindingFlags.Instance | BindingFlags.NonPublic)
								?? typeof(CancellationTokenSource).GetField("_callbackPartitions", BindingFlags.Instance | BindingFlags.NonPublic);

							// FieldType does not keep the nested type's fields alive under trimming.
							// The nested type name does, and Callbacks is what distinguishes a replacement list.
							Type? registrationsType = typeof(CancellationTokenSource).GetNestedType("Registrations", BindingFlags.NonPublic);
							callbacksField = registrationsType?.GetField("Callbacks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
								?? (registrationsField?.FieldType.IsArray == true
									? null
									: registrationsField?.FieldType.GetField("Callbacks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));

							// .NET Core 3.1 and .NET 5 keep Callbacks on each partition, not on the array.
							Type? partitionType = typeof(CancellationTokenSource).GetNestedType("CallbackPartition", BindingFlags.NonPublic)
								?? registrationsField?.FieldType.GetElementType();
							partitionCallbacksField = partitionType?.GetField("Callbacks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
							Volatile.Write(ref lookupState, registrationsField is null ? 2 : 1);
						}
					}

					state = Volatile.Read(ref lookupState);
				}

				field = registrationsField;
				return state == 1;
			}

			/// <summary>
			/// Gets a value indicating whether a cancel that started before the list was recorded has taken that list.
			/// </summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <param name="readable">Whether the runtime registration field can be read.</param>
			/// <param name="list">The first list observed after cancellation started. Updated on the first successful read.</param>
			/// <returns><see langword="true"/> when the original handoff is done or the source is gone.</returns>
			/// <remarks>
			/// The first list seen here may be the original list, still installed, or a replacement installed
			/// after <see cref="CancellationTokenSource.Cancel()"/> detached the original. The wait ends when
			/// that field becomes null or a different list, and it does not wait for callbacks.
			/// A null observation is remembered, because a replacement installed afterward stays in the field.
			/// Cancel invokes callbacks only after it detaches the list, so an installed list whose callback
			/// chain is already empty is not the list Cancel still has to take.
			/// </remarks>
#if NET
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Best-effort read of the runtime callback list. When the field is trimmed, the waiter falls back to the linked wait handle.")]
#endif
			private static bool UnverifiedHandoffComplete(CancellationTokenSource linked, bool readable, ref object? list)
			{
				if (!TryReadCancellation(linked, out bool canceled))
				{
					return true;
				}

				if (!canceled)
				{
					return false;
				}

				if (!readable)
				{
					return IsSignaled(linked);
				}

				if (!TryReadList(linked, out object? current))
				{
					return false;
				}

				if (current is null)
				{
					// Remember the empty field. A callback can install a replacement afterward,
					// and that replacement is not the list Cancel still has to take.
					list = NoRegistrations;
					return IsSignaled(linked);
				}

				if (ReferenceEquals(list, NoRegistrations))
				{
					// The field was empty after cancellation started. This list arrived later.
					return IsSignaled(linked);
				}

				if (TryReadCallbacksEmpty(current, out bool callbacksEmpty) && callbacksEmpty)
				{
					// The original list still holds its callbacks until Cancel detaches it.
					// An installed list with an empty callback chain was published after that detach,
					// and no later Cancel removes it. Waiting for the field to change would hang.
					return IsSignaled(linked);
				}

				if (list is null)
				{
					// The first list seen after cancellation may be the original, still installed,
					// or a replacement installed after the original was detached. Remember it only
					// long enough to notice the field change. Do not wait for callbacks.
					list = current;
					return false;
				}

				// A different list means the one observed after cancellation is no longer installed.
				// The original handoff is done even if a replacement remains. Waiting for callbacks
				// would deadlock a callback that is itself waiting for the prefetch token.
				return !ReferenceEquals(current, list) && IsSignaled(linked);
			}

			/// <summary>Gets a value indicating whether the cancellation wait handle has been signaled.</summary>
			/// <param name="linked">The compiler-linked source.</param>
			/// <returns><see langword="true"/> when the handle is signaled or the source has been disposed.</returns>
			/// <remarks>
			/// <see cref="CancellationTokenSource"/> can dispose its wait handle while this read is in progress.
			/// The handle getter can then return <see langword="null"/>, and <see cref="WaitHandle.WaitOne(int)"/>
			/// can observe a handle that was closed after the getter returned it.
			/// </remarks>
			private static bool IsSignaled(CancellationTokenSource linked)
			{
				try
				{
					WaitHandle? handle = linked.Token.WaitHandle;
					return handle is null || handle.WaitOne(0);
				}
				catch (Exception ex) when (ex is ObjectDisposedException or NullReferenceException)
				{
					// Dispose raced the getter or the wait. The source is gone, so this wait is over.
					return true;
				}
			}

			/// <summary>The registration list observed before <see cref="CancellationTokenSource.Cancel()"/>.</summary>
			/// <param name="readable">Whether the runtime field could be read.</param>
			/// <param name="list">The list instance, or <see langword="null"/> when there were no registrations.</param>
			/// <param name="verified">Whether <paramref name="list"/> was captured before cancellation started.</param>
			internal readonly struct Snapshot(bool readable, object? list, bool verified = false)
			{
				/// <summary>Gets a value indicating whether the runtime field could be read.</summary>
				internal bool Readable { get; } = readable;

				/// <summary>Gets the list instance captured before cancellation.</summary>
				internal object? List { get; } = list;

				/// <summary>Gets a value indicating whether <see cref="List"/> was captured before cancellation started.</summary>
				internal bool Verified { get; } = verified;

				/// <summary>Returns this snapshot marked as captured before cancellation.</summary>
				/// <returns>A snapshot with the same list identity.</returns>
				internal Snapshot AsVerified() => new(this.Readable, this.List, verified: true);
			}
		}

		/// <summary>Runs <see cref="CancellationTokenSource.Cancel()"/> off the caller and wakes that caller when the flag is set or the attempt ends.</summary>
		private sealed class LinkedCancelWork
		{
			private readonly OwnedCancellation owner;
			private readonly CancellationTokenSource linked;
			private readonly CancellationTokenRegistration seed;
			private readonly ManualResetEvent finished = new(false);

			internal LinkedCancelWork(OwnedCancellation owner, CancellationTokenSource linked, CancellationTokenRegistration seed)
			{
				this.owner = owner;
				this.linked = linked;
				this.seed = seed;
			}

			internal void Run()
			{
				try
				{
#pragma warning disable VSTHRD103 // Cancel is synchronous so callbacks are snapshotted before iterator disposal.
					CompilerLinkedCancellation.Cancel(this.linked);
#pragma warning restore VSTHRD103
				}
				catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
				{
					// Already disposed, or a callback threw after the flag was set.
				}
				finally
				{
					try
					{
						this.finished.Set();
					}
					catch (ObjectDisposedException)
					{
						// The waiter already observed the flag and released this event.
					}

					// Callbacks have returned. The owned source can be disposed now, and not before.
					this.owner.CompleteCancel();
					this.finished.Dispose();

					// Cancellation has finished, so Dispose does not wait on a callback ID.
					this.seed.Dispose();
				}
			}

			/// <summary>
			/// Blocks until <see cref="CancellationTokenSource.Cancel()"/> has taken the registration list.
			/// </summary>
			/// <param name="snapshot">The list captured before the worker calls <see cref="Run"/>.</param>
			/// <remarks>
			/// Another cancellation can win after this worker has seen the flag clear and then pause
			/// before it detaches the registration list. This worker's <see cref="CancellationTokenSource.Cancel()"/>
			/// returns without running callbacks in that window, so its completion is not the handoff.
			/// </remarks>
			internal void WaitUntilListTaken(LinkedRegistrationList.Snapshot snapshot)
			{
				if (Volatile.Read(ref this.owner.linkedHandoffObserved))
				{
					return;
				}

				object? list = snapshot.List;
				try
				{
					while (!LinkedRegistrationList.HasHandedOff(this.linked, snapshot, ref list))
					{
						// The other cancellation still owns the handoff. Poll until it takes the list
						// or the source is disposed. This worker finishing does not mean that happened.
						try
						{
							this.finished.WaitOne(1);
						}
						catch (ObjectDisposedException)
						{
							// The losing worker can finish and release this event before the winner
							// detaches the list. Keep waiting for that handoff.
							Thread.Sleep(1);
						}
					}
				}
				catch (ObjectDisposedException)
				{
					// IsTaken already treats a disposed linked source as a completed wait.
				}

				Volatile.Write(ref this.owner.linkedHandoffObserved, true);
			}
		}
	}
}
