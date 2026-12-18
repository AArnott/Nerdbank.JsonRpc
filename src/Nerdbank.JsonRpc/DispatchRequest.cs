// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Nerdbank.JsonRpc;

[TypeShape(Kind = TypeShapeKind.None)]
internal struct DispatchRequest
{
	internal JsonRpcSerializer UserDataSerializer => this.JsonRpc.UserDataSerializer;

	internal required JsonRpc JsonRpc { get; init; }

	internal required object? TargetInstance { get; init; }

	internal required JsonRpcRequest Request { get; init; }

	internal required RpcCallState CallState { get; init; }

	internal required CancellationToken CancellationToken { get; init; }

	/// <summary>Gets the cancellation lease for this request, when the request has an id.</summary>
	internal InboundRequestCancellation? RequestCancellation { get; init; }

	internal bool IsNotification => this.Request.Id is null;

	/// <summary>Gets or sets the process-local identifier used to correlate dispatch diagnostics.</summary>
	internal long DiagnosticOperationId { get; set; }

	/// <summary>
	/// Gets a value indicating whether this request is being canceled.
	/// The token flag is enough once <see cref="CancellationTokenSource.Cancel()"/> has run.
	/// <see cref="InboundRequestCancellation.HasCancelStarted"/> covers the earlier window, after
	/// <see cref="InboundRequestCancellation.Cancel"/> has begun and before that flag is set.
	/// </summary>
	/// <returns><see langword="true"/> when a cancellation of this request should be reported as <see cref="JsonRpcErrorCode.RequestCancelled"/>.</returns>
	internal readonly bool IsCancellationInProgress()
	{
		try
		{
			if (this.CancellationToken.IsCancellationRequested)
			{
				return true;
			}
		}
		catch (ObjectDisposedException)
		{
			return true;
		}

		return this.RequestCancellation is { HasCancelStarted: true };
	}
}
