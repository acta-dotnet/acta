using System.Buffers;
using System.Text.Json;

namespace Acta;

/// <summary>
/// Reads and writes the system JSON envelope stored on the parent's <c>sys.child.{ref}</c> signal
/// checkpoint. Hand-rolled rather than the registered serializer: the contract is pinned and must not
/// change when a consumer swaps the JSON format. The envelope carries terminal state (<c>status</c>, the landing
/// <c>executionNumber</c> when known) and a failed landing's <c>failureMessage</c>, which only
/// <c>complete_executions</c> writes, building the same shape in SQL for its in-transaction raise; <see cref="Write"/>
/// serves the C#-side raises (cancel, reclaim, maintenance backstop), whose failure reason stays on the child's timeline.
/// </summary>
internal static class ChildOutcomeEnvelope
{
    public static byte[] Write(JobStatusCode status, long? executionNumber)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("status", (short)status);
            if (executionNumber is { } number)
            {
                writer.WriteNumber("executionNumber", number);
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static (JobStatusCode Status, long? ExecutionNumber, string? FailureMessage) Parse(ReadOnlySpan<byte> utf8)
    {
        short status = 0;
        long? executionNumber = null;
        string? failureMessage = null;

        var reader = new Utf8JsonReader(utf8);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("status"u8))
            {
                reader.Read();
                status = reader.GetInt16();
            }
            else if (reader.ValueTextEquals("executionNumber"u8))
            {
                reader.Read();
                executionNumber = reader.GetInt64();
            }
            else if (reader.ValueTextEquals("failureMessage"u8))
            {
                reader.Read();
                failureMessage = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return status == 0
            ? throw new InvalidOperationException("Child outcome envelope is missing status.")
            : ((JobStatusCode)status, executionNumber, failureMessage);
    }
}
