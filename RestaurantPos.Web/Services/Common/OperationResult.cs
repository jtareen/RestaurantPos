namespace RestaurantPos.Web.Services.Common;

/// <summary>
/// One failure from a service call. <see cref="Code"/> is machine-readable so a page can
/// route the message onto the field that caused it; <see cref="Description"/> is what the
/// user reads.
/// </summary>
public sealed record OperationError(string Code, string Description);

/// <summary>
/// Result type for domain services. Deliberately shaped like <c>IdentityResult</c> so pages
/// can keep one error-routing path whether the call went to Identity or to a domain service.
/// </summary>
public sealed class OperationResult
{
    public bool Succeeded { get; private init; }

    public IReadOnlyList<OperationError> Errors { get; private init; } = [];

    public static OperationResult Success { get; } = new() { Succeeded = true };

    public static OperationResult Fail(string code, string description) =>
        new() { Succeeded = false, Errors = [new OperationError(code, description)] };

    public static OperationResult Fail(params OperationError[] errors) =>
        new() { Succeeded = false, Errors = errors };

    /// <summary>For row actions that have no form to attach errors to.</summary>
    public string FirstMessage(string fallback) =>
        Errors.Count > 0 ? Errors[0].Description : fallback;
}