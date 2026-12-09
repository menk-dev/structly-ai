using System.Text;
using System.Text.Json;

namespace Structly.AI.Providers;

/// <summary>Reads UTF-8 Server-Sent Events frames with byte ceilings and inactivity deadlines.</summary>
public static class SseStreamReader
{
    /// <summary>Reads SSE frames until the callback returns true or the stream ends.</summary>
    public static async Task<bool> ReadAsync(Stream stream, ProviderExecution execution, TimeSpan? inactivityTimeout,
        long maxBytes, Func<string?, string, ValueTask<bool>> onEvent)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(onEvent);
        execution.StartInactivity(inactivityTimeout);
        using var line = new MemoryStream();
        var data = new StringBuilder();
        string? eventName = null;
        var utf8 = new UTF8Encoding(false, true);
        var chunk = new byte[8192];
        long bytes = 0;
        var afterCr = false;
        var firstLine = true;
        var done = false;
        try
        {
            while(!done)
            {
                var count = await execution.Await(stream.ReadAsync(chunk, execution.Token).AsTask()).ConfigureAwait(false);
                if(count == 0)
                    break;

                bytes += count;
                if(bytes > maxBytes)
                    throw new JsonException("Stream exceeds size ceiling.");

                for(var index = 0; index < count && !done; index++)
                {
                    var value = chunk[index];
                    if(afterCr && value == 10)
                    {
                        afterCr = false;
                        continue;
                    }

                    afterCr = value == 13;
                    if(value is not (10 or 13))
                    {
                        line.WriteByte(value);
                        continue;
                    }

                    execution.ResetInactivity(inactivityTimeout);
                    var text = utf8.GetString(line.GetBuffer(), 0, (int)line.Length);
                    line.SetLength(0);
                    if(firstLine && text.StartsWith('\uFEFF'))
                        text = text[1..];

                    firstLine = false;
                    if(text.Length != 0)
                    {
                        if(text.StartsWith(':'))
                            continue;

                        var colon = text.IndexOf(':');
                        var field = colon < 0 ? text : text[..colon];
                        var fieldValue = colon < 0 ? "" : text[(colon + 1)..];
                        if(fieldValue.StartsWith(' '))
                            fieldValue = fieldValue[1..];

                        if(field == "data")
                        {
                            if(data.Length > 0)
                                data.Append('\n');

                            data.Append(fieldValue);
                        }
                        else if(field == "event")
                            eventName = fieldValue;

                        continue;
                    }

                    if(data.Length == 0)
                    {
                        eventName = null;
                        continue;
                    }

                    var frameEvent = eventName;
                    var frameData = data.ToString();
                    eventName = null;
                    data.Clear();
                    // Observer/callback latency is host processing, not provider inactivity.
                    execution.StopInactivity();
                    try
                    {
                        done = await onEvent(frameEvent, frameData).ConfigureAwait(false);
                    }
                    finally
                    {
                        if(!done)
                            execution.ResetInactivity(inactivityTimeout);
                    }

                    execution.Token.ThrowIfCancellationRequested();
                }
            }

            return done;
        }
        catch(DecoderFallbackException)
        {
            throw new JsonException("Invalid UTF-8 event.");
        }
        finally
        {
            execution.StopInactivity();
        }
    }
}
