namespace DocuMind.Domain.Common;

public sealed record Error(string Code, string Message);

public sealed class Result<T> where T : notnull
{
    private readonly T? _value;
    private Result(T? value, Error? error) => (_value, Error) = (value, error);

    public Error? Error { get; }
    public bool IsSuccess => Error is null;
    public T Value => IsSuccess ? _value! : throw new InvalidOperationException("No value on failure.");

    public static Result<T> Success(T value) => new(value, null);
    public static Result<T> Failure(Error error) => new(default, error ?? throw new ArgumentNullException(nameof(error)));
}
