using System.Diagnostics.CodeAnalysis;
using System;
using System.Diagnostics.Contracts;

namespace Soenneker.Utils.String.Abstract;

/// <summary>
/// A utility library for useful String operations
/// </summary>
public interface IStringUtil
{
    /// <summary>
    /// Returns the text after the last at-sign when non-empty text exists on both sides. This is not email-address validation.
    /// </summary>
    /// <param name="address">The email address.</param>
    /// <returns>The suffix after the last at-sign, or null when it cannot be extracted.</returns>
    [Pure]
    string? GetDomainFromEmail(string address);

    /// <summary>
    /// Parses a query string into an instance of the specified model type.
    /// </summary>
    /// <remarks>Binds public setters using invariant culture. Empty nullable values become null.</remarks>
    /// <typeparam name="T">The type of the model to populate with the query string parameters.</typeparam>
    /// <param name="queryString">The query string to parse.</param>
    /// <returns>An instance of the specified model type populated with the query string parameters.</returns>
    /// <exception cref="ArgumentNullException">Thrown when the query string is null.</exception>
    /// <exception cref="InvalidCastException">Thrown when a query string parameter cannot be converted to the corresponding property type.</exception>
    [Pure]
    T ParseQueryString<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string queryString) where T : new();
}
