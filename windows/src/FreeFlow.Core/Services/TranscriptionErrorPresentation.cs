using System.Net.Http;
using System.Net.Sockets;

namespace FreeFlow.Core.Services;

/// <summary>User-facing transcription error text. Port of TranscriptionErrorPresentationCore.swift.</summary>
public static class TranscriptionErrorPresentation
{
    public static string Message(Exception error, bool isOnline)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ProviderTimeoutException:
                case TimeoutException:
                    return isOnline ? "Request timed out — try again" : "No internet — check connection";
                case SocketException socket when socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted:
                    return "Connection lost — retry or try another network";
                case SocketException:
                    return "No internet — check connection";
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }:
                    return "No internet — check connection";
            }
        }

        var lower = error.Message.ToLowerInvariant();
        if (lower.Contains("timed out", StringComparison.Ordinal) || lower.Contains("timeout", StringComparison.Ordinal))
        {
            return isOnline ? "Request timed out — try again" : "No internet — check connection";
        }

        if (lower.Contains("offline", StringComparison.Ordinal) || lower.Contains("internet connection", StringComparison.Ordinal)
            || lower.Contains("not connected", StringComparison.Ordinal) || lower.Contains("network", StringComparison.Ordinal)
            || lower.Contains("could not reach", StringComparison.Ordinal))
        {
            return "No internet — check connection";
        }

        return error.Message;
    }
}
