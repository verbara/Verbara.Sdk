using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;

namespace Verbara.Sdk.Ami.Internal;

/// <summary>
/// Serializes AMI actions to the wire protocol format using PipeWriter.
/// Format:
///   Action: ActionName\r\n
///   ActionID: id\r\n
///   Key: Value\r\n
///   \r\n
/// </summary>
/// <remarks>
/// A line break (CR or LF) inside the action name, the ActionID, a field key or a field value is
/// rejected with <see cref="ArgumentException"/>: on the wire it would end the header early, and a
/// blank line would end the action, so one action would be split into several. A NUL anywhere is
/// rejected too: Asterisk reads each header as a C string, cuts it at the NUL and still runs the
/// action. So is a header line (key, <c>": "</c> and value) longer than
/// <see cref="AmiHeaderLine.MaxHeaderLineBytes"/> UTF-8 bytes, the Action and ActionID lines
/// included, which Asterisk refuses. So is an action of more than
/// <see cref="AmiHeaderLine.MaxMessageLines"/> header lines, the Action and ActionID lines counted
/// and the blank line not, which Asterisk refuses as a whole; the fields are read no further than
/// the first line past that bound. Every string of an
/// action is checked before the first byte of that action is requested from the
/// <see cref="PipeWriter"/>, so a rejected action leaves nothing behind in it. Like the
/// <see cref="PipeWriter"/> it wraps, an instance is not safe for concurrent use.
/// </remarks>
public sealed class AmiProtocolWriter
{
    private const string ActionKey = "Action";
    private const string ActionIdKey = "ActionID";

    private static ReadOnlySpan<byte> CrLf => "\r\n"u8;
    private static ReadOnlySpan<byte> ColonSpace => ": "u8;

    private readonly PipeWriter _writer;

    public AmiProtocolWriter(PipeWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Write an AMI action as key-value text followed by a blank line terminator.
    /// </summary>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="actionName"/>, <paramref name="actionId"/>, or a key or value in
    /// <paramref name="fields"/> contains a line break (CR or LF) or a NUL, or one of the action's
    /// header lines (key, <c>": "</c> and value, CRLF not counted) is longer than 1022 UTF-8 bytes; or
    /// the action has more than 128 header lines, the Action and ActionID lines counted (the fields are
    /// read no further than the 129th line). Nothing of the action is written. The message names the
    /// field but never includes its value.
    /// </exception>
    /// <exception cref="System.ArgumentNullException">
    /// <paramref name="actionName"/> or <paramref name="actionId"/> is <see langword="null"/>, or a key
    /// or value in <paramref name="fields"/> is. Nothing of the action is written.
    /// </exception>
    public async ValueTask WriteActionAsync(string actionName, string actionId,
        IEnumerable<KeyValuePair<string, string>>? fields = null,
        CancellationToken cancellationToken = default)
    {
        await WriteActionFlushAsync(actionName, actionId, fields, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="WriteActionAsync"/>, which also returns whether the flush found the reading side of the output
    /// completed: a transport released while the action was being written, or before it was, completes its output's
    /// reader, and the flush then returns with <see cref="FlushResult.IsCompleted"/> set instead of throwing. The action
    /// did not reach the peer.
    /// </summary>
    /// <returns><see langword="true"/> when the transport's output was completed, so the action was not sent.</returns>
    internal async ValueTask<bool> WriteActionFlushAsync(string actionName, string actionId,
        IEnumerable<KeyValuePair<string, string>>? fields, CancellationToken cancellationToken)
    {
        // WriteMessage reads a null name or ID as "no such header", so null must stop here.
        ArgumentNullException.ThrowIfNull(actionName);
        ArgumentNullException.ThrowIfNull(actionId);

        WriteMessage(actionName, actionId, fields);
        var flushed = await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return flushed.IsCompleted;
    }

    /// <summary>
    /// Write a raw dictionary of fields (used by source-generated serializers).
    /// The caller is responsible for including Action and ActionID fields.
    /// </summary>
    /// <exception cref="System.ArgumentException">
    /// A key or value in <paramref name="fields"/> contains a line break (CR or LF) or a NUL, or a
    /// field's line (key, <c>": "</c> and value, CRLF not counted) is longer than 1022 UTF-8 bytes; or
    /// <paramref name="fields"/> holds more than 128 lines, the caller's Action and ActionID lines
    /// counted (they are read no further than the 129th). Nothing of the action is written. The
    /// message names the field but never includes its value.
    /// </exception>
    /// <exception cref="System.ArgumentNullException">
    /// <paramref name="fields"/> is <see langword="null"/>, or a key or value in it is. Nothing of the
    /// action is written.
    /// </exception>
    public async ValueTask WriteFieldsAsync(IEnumerable<KeyValuePair<string, string>> fields,
        CancellationToken cancellationToken = default)
    {
        // WriteMessage reads null fields as "no fields", which would write a lone blank line.
        ArgumentNullException.ThrowIfNull(fields);

        WriteMessage(null, null, fields);
        await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates and measures the whole action first — enumerating <paramref name="fields"/> exactly
    /// once and keeping the pairs it yields — and only then encodes it into a single span of the
    /// <see cref="PipeWriter"/>. The strings written are the strings that were checked, even when
    /// <paramref name="fields"/> is a lazy iterator that would yield different ones a second time.
    /// </summary>
    private void WriteMessage(string? actionName, string? actionId,
        IEnumerable<KeyValuePair<string, string>>? fields)
    {
        var inline = default(InlineFields);
        Span<KeyValuePair<string, string>> buffer = inline;
        KeyValuePair<string, string>[]? rented = null;

        try
        {
            // Phase 1: validate and measure. Nothing touches the PipeWriter here.
            var total = CrLf.Length; // blank line terminator

            if (actionName is not null)
            {
                // One scan for CR, LF and NUL; which one it found is decided only on the throwing path.
                if (AmiHeaderLine.ContainsLineBreakOrNul(actionName))
                    ThrowInvalid(AmiHeaderLine.ContainsLineBreak(actionName) ? LineBreakInActionName : NulInActionName,
                        nameof(actionName));
                var line = AmiHeaderLine.ByteCount(ActionKey, actionName);
                if (AmiHeaderLine.IsTooLong(line))
                    ThrowLineTooLong("The AMI action line", line, nameof(actionName));
                total = checked(total + line + CrLf.Length);
            }

            if (actionId is not null)
            {
                if (AmiHeaderLine.ContainsLineBreakOrNul(actionId))
                    ThrowInvalid(AmiHeaderLine.ContainsLineBreak(actionId) ? LineBreakInActionId : NulInActionId,
                        nameof(actionId));
                var line = AmiHeaderLine.ByteCount(ActionIdKey, actionId);
                if (AmiHeaderLine.IsTooLong(line))
                    ThrowLineTooLong("The AMI ActionID line", line, nameof(actionId));
                total = checked(total + line + CrLf.Length);
            }

            var count = 0;
            if (fields is not null)
            {
                // The fields that fit in one message beside the Action and ActionID lines written above.
                var maxFields = AmiHeaderLine.MaxMessageLines
                    - (actionName is null ? 0 : 1) - (actionId is null ? 0 : 1);
                foreach (var field in fields)
                {
                    // This field would be the line past the bound: refuse before checking or keeping it, and read on no further.
                    if (count == maxFields)
                        ThrowTooManyLines(nameof(fields));

                    // The key's own problems are reported before the value's.
                    if (AmiHeaderLine.ContainsLineBreakOrNul(field.Key))
                        ThrowInvalidFieldKey(field.Key, count, nameof(fields));
                    if (AmiHeaderLine.ContainsLineBreakOrNul(field.Value))
                        ThrowInvalidFieldValue(field.Key, field.Value, nameof(fields));

                    var line = AmiHeaderLine.ByteCount(field.Key, field.Value);
                    if (AmiHeaderLine.IsTooLong(line))
                        ThrowFieldLineTooLong(field.Key, count, line, nameof(fields));
                    total = checked(total + line + CrLf.Length);

                    if (count == buffer.Length)
                        buffer = Grow(buffer, ref rented);
                    buffer[count++] = field;
                }
            }

            // Phase 2: the action is valid in full; encode it into one span and commit it once.
            var span = _writer.GetSpan(total);
            var written = 0;

            if (actionName is not null)
                written += EncodeField(span[written..], ActionKey, actionName);
            if (actionId is not null)
                written += EncodeField(span[written..], ActionIdKey, actionId);

            foreach (var field in buffer[..count])
                written += EncodeField(span[written..], field.Key, field.Value);

            CrLf.CopyTo(span[written..]);
            written += CrLf.Length;

            _writer.Advance(written);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<KeyValuePair<string, string>>.Shared.Return(rented, clearArray: true);
        }
    }

    private static int EncodeField(Span<byte> destination, string key, string value)
    {
        var written = Encoding.UTF8.GetBytes(key, destination);
        ColonSpace.CopyTo(destination[written..]);
        written += ColonSpace.Length;
        written += Encoding.UTF8.GetBytes(value, destination[written..]);
        CrLf.CopyTo(destination[written..]);
        return written + CrLf.Length;
    }

    /// <summary>
    /// Moves the kept pairs to a pooled array twice the size. Only actions with more fields than
    /// <see cref="InlineFields"/> holds get here.
    /// </summary>
    private static Span<KeyValuePair<string, string>> Grow(
        ReadOnlySpan<KeyValuePair<string, string>> current, ref KeyValuePair<string, string>[]? rented)
    {
        var larger = ArrayPool<KeyValuePair<string, string>>.Shared.Rent(current.Length * 2);
        current.CopyTo(larger);

        if (rented is not null)
            ArrayPool<KeyValuePair<string, string>>.Shared.Return(rented, clearArray: true);

        rented = larger;
        return larger;
    }

    private const string LineBreakInActionName =
        "The AMI action name contains a line break (CR or LF), which would split one action into several on the wire.";

    private const string LineBreakInActionId =
        "The AMI ActionID contains a line break (CR or LF), which would split one action into several on the wire.";

    private const string NulInActionName =
        "The AMI action name contains a NUL character, at which Asterisk would silently cut it and still read the action.";

    private const string NulInActionId =
        "The AMI ActionID contains a NUL character, at which Asterisk would silently cut it and still read the action.";

    // Neither a key nor a value is named: the bound is the action's, not one field's.
    [DoesNotReturn]
    private static void ThrowTooManyLines(string paramName) =>
        throw new ArgumentException(
            string.Create(CultureInfo.InvariantCulture,
                $"The AMI action has more than {AmiHeaderLine.MaxMessageLines} header lines, the Action and ActionID lines counted; Asterisk reads at most {AmiHeaderLine.MaxMessageLines} lines in one message and refuses the action past that. No field is shown."),
            paramName);

    [DoesNotReturn]
    private static void ThrowInvalid(string message, string paramName) =>
        throw new ArgumentException(message, paramName);

    // The line is named by what it is, and measured; the string itself is never shown.
    [DoesNotReturn]
    private static void ThrowLineTooLong(string line, int bytes, string paramName) =>
        throw new ArgumentException(
            string.Create(CultureInfo.InvariantCulture,
                $"{line} is {bytes} bytes in UTF-8 (key, ': ' and value, without the CRLF); Asterisk reads at most {AmiHeaderLine.MaxHeaderLineBytes} bytes in one header line and refuses the action past that. The value is not shown."),
            paramName);

    // Cold path: the one-pass scan found CR, LF or NUL in the key; a line break is reported first.
    [DoesNotReturn]
    private static void ThrowInvalidFieldKey(string key, int index, string paramName)
    {
        if (AmiHeaderLine.ContainsLineBreak(key))
            ThrowLineBreakInFieldKey(index, paramName);
        ThrowNulInFieldKey(index, paramName);
    }

    // Cold path: the one-pass scan found CR, LF or NUL in the value; a line break is reported first.
    [DoesNotReturn]
    private static void ThrowInvalidFieldValue(string key, string value, string paramName)
    {
        if (AmiHeaderLine.ContainsLineBreak(value))
            ThrowLineBreakInFieldValue(key, paramName);
        ThrowNulInFieldValue(key, paramName);
    }

    [DoesNotReturn]
    private static void ThrowNulInFieldKey(int index, string paramName) =>
        throw new ArgumentException(
            string.Create(CultureInfo.InvariantCulture,
                $"The key of the AMI field at index {index} contains a NUL character, at which Asterisk would silently cut it and still read the action."),
            paramName);

    // Only the key is named: field values can be secrets.
    [DoesNotReturn]
    private static void ThrowNulInFieldValue(string key, string paramName) =>
        throw new ArgumentException(
            $"The value of AMI field '{key}' contains a NUL character, at which Asterisk would silently cut the value and still run the action. The value is not shown.",
            paramName);

    // A key longer than AmiHeaderLine.MaxNamedKeyChars is named by its position, so the message stays short.
    [DoesNotReturn]
    private static void ThrowFieldLineTooLong(string key, int index, int bytes, string paramName) =>
        throw new ArgumentException(
            key.Length > AmiHeaderLine.MaxNamedKeyChars
                ? string.Create(CultureInfo.InvariantCulture,
                    $"The line of the AMI field at index {index} is {bytes} bytes in UTF-8 (key, ': ' and value, without the CRLF); Asterisk reads at most {AmiHeaderLine.MaxHeaderLineBytes} bytes in one header line and refuses the action past that. The value is not shown.")
                : string.Create(CultureInfo.InvariantCulture,
                    $"The line of AMI field '{key}' is {bytes} bytes in UTF-8 (key, ': ' and value, without the CRLF); Asterisk reads at most {AmiHeaderLine.MaxHeaderLineBytes} bytes in one header line and refuses the action past that. The value is not shown."),
            paramName);

    // The key itself is the offending string here, so the field is identified by its position.
    [DoesNotReturn]
    private static void ThrowLineBreakInFieldKey(int index, string paramName) =>
        throw new ArgumentException(
            string.Create(CultureInfo.InvariantCulture,
                $"The key of the AMI field at index {index} contains a line break (CR or LF), which would split one action into several on the wire."),
            paramName);

    // Only the key is named: field values can be secrets.
    [DoesNotReturn]
    private static void ThrowLineBreakInFieldValue(string key, string paramName) =>
        throw new ArgumentException(
            $"The value of AMI field '{key}' contains a line break (CR or LF), which would split one action into several on the wire. The value is not shown.",
            paramName);

    /// <summary>Stack storage for the pairs of a typical action, so the common case rents nothing.</summary>
    [InlineArray(16)]
    private struct InlineFields
    {
        private KeyValuePair<string, string> _element0;
    }
}
