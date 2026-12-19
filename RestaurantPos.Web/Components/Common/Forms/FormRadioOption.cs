/// <summary>
/// One choice in <c>FormRadioGroup</c>. Callers map their own values onto this, so the control
/// stays ignorant of what it is choosing between.
/// </summary>
/// <param name="Value">What comes back when this choice is picked.</param>
/// <param name="Label">The text beside the button.</param>
public sealed record FormRadioOption<TValue>(TValue Value, string Label);
