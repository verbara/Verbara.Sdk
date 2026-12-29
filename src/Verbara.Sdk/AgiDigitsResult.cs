namespace Verbara.Sdk;

/// <summary>
/// What a <c>GET DATA</c> read returns (<see cref="IAgiChannel.GetDataAsync"/>): the keys the caller typed, and whether
/// the read ended because its timeout ran out.
/// </summary>
/// <param name="Digits">
/// The keys Asterisk sent back, as text, in the order they were pressed; empty when none was. A <c>#</c> that ended the
/// read is not included.
/// </param>
/// <param name="TimedOut">
/// <see langword="true"/> when Asterisk ended the read on its timeout (it replies <c>(timeout)</c> after the digits),
/// with or without digits typed before it; <see langword="false"/> when the read ended on the maximum number of digits or
/// on <c>#</c>.
/// </param>
/// <remarks>
/// <para>
/// Asterisk sends <c>200 result=12 (timeout)</c> after the keys <c>1 2</c> and nothing more (<c>("12", true)</c>),
/// <c>200 result=1234</c> once the maximum of 4 is reached (<c>("1234", false)</c>), <c>200 result=12</c> after
/// <c>1 2 #</c> (<c>("12", false)</c>), <c>200 result=</c> after <c>#</c> alone (<c>("", false)</c>) and
/// <c>200 result= (timeout)</c> when no key came (<c>("", true)</c>). Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0.
/// </para>
/// <para>
/// <see cref="ToString"/> prints <see cref="Digits"/>: do not log the result where the keys the caller typed, such as a PIN
/// or a card number, must not appear.
/// </para>
/// </remarks>
public sealed record AgiDigitsResult(string Digits, bool TimedOut);
