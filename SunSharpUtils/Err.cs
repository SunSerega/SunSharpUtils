using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace SunSharpUtils;

/// <summary>
/// Type of exception that should be handled by only displaying a message to the user
/// </summary>
/// <remarks>
/// </remarks>
public sealed class MessageException(String message) : Exception(message)
{
    /// <summary>
    /// </summary>
    public override String ToString() => this.Message;
}

/// <summary>
/// Centralized error handling
/// </summary>
public static class Err
{

    #region InitedHandler

    /// <summary>
    /// </summary>
    public sealed class InitedHandler(Action<Exception> handle)
    {
        private readonly Action<Exception> handle = handle;

        #region Handle

        /// <summary>
        /// Invokes the handle callback, set on init
        /// </summary>
        public void Handle(Exception e) =>
            this.handle.Invoke(e);

        /// <summary>
        /// Passes MessageException to handler
        /// </summary>
        public void Handle(String message) =>
            this.Handle(new MessageException(message));

        #endregion

        #region HandleDuring

        /// <summary>
        /// Executes body action, using <see cref="Handle(Exception)"/> to handle any exception
        /// </summary>
        /// <param name="body"></param>
        public void HandleDuring(Action body)
        {
            try
            {
                body.Invoke();
            }
            catch (Exception e)
            {
                this.Handle(e);
            }
        }

        /// <inheritdoc cref="HandleDuring(Action)"/>
        public async Task HandleDuringAsync(Func<Task> body)
        {
            try
            {
                await body.Invoke();
            }
            catch (Exception e)
            {
                this.Handle(e);
            }
        }

        #endregion

    }

    #endregion

    #region Global init

    /// <summary>
    /// </summary>
    public readonly record struct InitConfig
    {
        /// <summary>
        /// Error handler
        /// </summary>
        public required Action<Exception> Handle { get; init; }
    }

    /// <summary>
    /// </summary>
    public static InitedHandler? DefaultHandler { get; private set; }
    /// <summary>
    /// </summary>
    public static InitedHandler DefaultHandlerOrThrow => DefaultHandler ?? throw new InvalidOperationException("Err.Init() not called");

    /// <summary>
    /// </summary>
    public static void Init(InitConfig config)
    {
        if (DefaultHandler is not null)
            throw new InvalidOperationException("Err.Init() called twice");
        DefaultHandler = new InitedHandler(config.Handle);
    }

    #endregion

    #region Static forward

    /// <inheritdoc cref="InitedHandler.Handle(Exception)"/>
    public static void Handle(Exception e) =>
        DefaultHandlerOrThrow.Handle(e);

    /// <inheritdoc cref="InitedHandler.Handle(String)"/>
    public static void Handle(String message) =>
        DefaultHandlerOrThrow.Handle(message);

    /// <inheritdoc cref="InitedHandler.HandleDuring(Action)"/>
    public static void HandleDuring(Action body) =>
        DefaultHandlerOrThrow.HandleDuring(body);

    /// <inheritdoc cref="InitedHandler.HandleDuringAsync(Func{Task})"/>
    public static async Task HandleDuringAsync(Func<Task> body) =>
        await DefaultHandlerOrThrow.HandleDuringAsync(body);

    #endregion

    #region TryCatch

    /// <summary>
    /// Tries to execute the body function and catches any exception
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="body"></param>
    /// <param name="result"></param>
    /// <param name="exception"></param>
    /// <param name="filter"></param>
    /// <returns></returns>
    public static Boolean TryCatch<T>(Func<T> body, [MaybeNullWhen(false)] out T result, [NotNullWhen(false)] out Exception? exception, Predicate<Exception>? filter = null) =>
        Err<Exception>.TryCatch(body, out result, out exception, filter);

    /// <summary>
    /// Tries to execute the body function and catches any exception
    /// </summary>
    /// <param name="body"></param>
    /// <param name="exception"></param>
    /// <param name="filter"></param>
    /// <returns></returns>
    public static Boolean TryCatch(Action body, [NotNullWhen(false)] out Exception? exception, Predicate<Exception>? filter = null) =>
        Err<Exception>.TryCatch(body, out exception, filter);

    #endregion

}

/// <inheritdoc cref="Err"/>
public static class Err<TException>
    where TException : Exception
{

    #region TryCatch

    /// <summary>
    /// Tries to execute the body function and catches a specific exception type
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="body"></param>
    /// <param name="result"></param>
    /// <param name="exception"></param>
    /// <param name="filter"></param>
    /// <returns></returns>
    public static Boolean TryCatch<T>(Func<T> body, [MaybeNullWhen(false)] out T result, [NotNullWhen(false)] out TException? exception, Predicate<TException>? filter = null)
    {
        try
        {
            result = body.Invoke();
            exception = default;
            return true;
        }
        catch (TException e) when (filter?.Invoke(e) ?? true)
        {
            result = default;
            exception = e;
            return false;
        }
    }

    /// <summary>
    /// Tries to execute the body function and catches a specific exception type
    /// </summary>
    /// <param name="body"></param>
    /// <param name="exception"></param>
    /// <param name="filter"></param>
    /// <returns></returns>
    public static Boolean TryCatch(Action body, [NotNullWhen(false)] out TException? exception, Predicate<TException>? filter = null)
    {
        try
        {
            body.Invoke();
            exception = default;
            return true;
        }
        catch (TException e) when (filter?.Invoke(e) ?? true)
        {
            exception = e;
            return false;
        }
    }

    #endregion

}