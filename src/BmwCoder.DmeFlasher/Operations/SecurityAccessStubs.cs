using System.Security.Cryptography;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Operations;

/// <summary>Observed MEVD17.2.G UDS SecurityAccess (0x27) seed subfunctions.</summary>
public enum SecurityAccessLevel : byte
{
    /// <summary>Coding session authorization (27 01 / 27 02).</summary>
    Coding = 0x01,

    /// <summary>Programming session authorization (27 11 / 27 12).</summary>
    Programming = 0x11
}

/// <summary>Pluggable boundary for computing a SecurityAccess (0x27) key outside this repository.</summary>
public interface ISecurityAccessKeyProvider
{
    Task<byte[]> ComputeKeyAsync(SecurityAccessLevel level, ReadOnlyMemory<byte> seed,
        CancellationToken cancellationToken);
}

/// <summary>
/// Pluggable boundary for generating a MEVD17.2.G UDS <c>SecurityAccess</c> (<c>0x27</c>) response (U23).
/// </summary>
/// <remarks>
/// Used to unlock both the <b>programming session</b> (<c>27 11</c>/<c>27 12</c>) and the
/// <b>coding session</b> (<c>27 01</c>/<c>27 02</c>). The returned payload omits the UDS
/// service prefix and subfunction bytes (<c>0x27 0x12</c> / <c>0x27 0x02</c>).
/// </remarks>
public interface ISecurityResponseGenerator
{
    /// <summary>
    /// Computes the 132-byte <c>SecurityAccess</c> response (<c>0x00000020</c> header + 128-byte signature)
    /// for the given bootloader and ECU challenge seed.
    /// </summary>
    /// <param name="activeBootloaderId">
    /// Bootloader ID currently running on the DME (e.g. <c>00001A83</c>, <c>BTLD_00001A90_060_000_001</c>).
    /// Embedded in the signed message.
    /// </param>
    /// <param name="seed">Raw challenge seed returned by the ECU in <c>67 11</c> or <c>67 01</c>.</param>
    /// <param name="keyBootloaderId">
    /// Optional parent bootloader key domain to sign with when it differs from <paramref name="activeBootloaderId"/>
    /// (for example, <c>BTLD_00001A90</c> signing under the stock <c>00001A83</c> key domain).
    /// </param>
    /// <returns>The 132-byte signed response payload.</returns>
    byte[] GenerateResponse(string activeBootloaderId, ReadOnlySpan<byte> seed, string? keyBootloaderId = null);
}

/// <summary>Obtains authorized access to the programming session on the same owned connection.</summary>
public interface IProgrammingSessionAuthorization
{
    Task AuthorizeAsync(CancellationToken cancellationToken);
}

/// <summary>Executes a standard UDS SecurityAccess (0x27) seed/key exchange using an injected key provider.</summary>
public sealed class SecurityAccessClient(IUdsClient uds, ISecurityAccessKeyProvider keyProvider)
{
    public const byte Dme = DmeDiagnostics.Address;

    public async Task UnlockAsync(SecurityAccessLevel level, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level));

        byte requestSeed = (byte)level;
        byte sendKey = (byte)(requestSeed + 1);

        byte[] seed = await ConfirmedResponse.SendAsync(
            uds, Dme, [0x27, requestSeed], [0x67, requestSeed], cancellationToken, exact: false)
            .ConfigureAwait(false);

        if (seed.Length == 0)
            throw new FormatException("The ECU returned an empty SecurityAccess seed.");

        byte[] key = await keyProvider.ComputeKeyAsync(level, seed, cancellationToken).ConfigureAwait(false);
        if (key.Length == 0)
            throw new InvalidOperationException("The key provider returned an empty SecurityAccess key.");

        byte[] request = [0x27, sendKey, .. key];
        try
        {
            await ConfirmedResponse.SendAsync(
                uds, Dme, request, [0x67, sendKey], cancellationToken, exact: true)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(request);
            CryptographicOperations.ZeroMemory(key);
        }
    }
}

/// <summary>
/// Computes SecurityAccess (0x27) keys from an authentication-key XML database (U23), for a bootloader
/// identity determined by the caller (for example, from the DME's <c>F101</c> SVK <c>btld</c> entry).
/// </summary>
public sealed class XmlSecurityAccessKeyProvider : ISecurityAccessKeyProvider
{
    private readonly ISecurityResponseGenerator _generator;
    private readonly string _activeBootloaderId;
    private readonly string? _keyBootloaderId;

    public XmlSecurityAccessKeyProvider(string xmlPath, string activeBootloaderId, string? keyBootloaderId = null)
        : this(new XmlSecurityResponseGenerator(xmlPath), activeBootloaderId, keyBootloaderId)
    {
    }

    public XmlSecurityAccessKeyProvider(ISecurityResponseGenerator generator, string activeBootloaderId,
        string? keyBootloaderId = null)
    {
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _activeBootloaderId = activeBootloaderId ?? throw new ArgumentNullException(nameof(activeBootloaderId));
        _keyBootloaderId = keyBootloaderId;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <paramref name="level"/> only selects which seed subfunction the ECU issued; the response itself
    /// depends solely on the bootloader identity and seed, so it is not otherwise consulted here.
    /// </remarks>
    public Task<byte[]> ComputeKeyAsync(SecurityAccessLevel level, ReadOnlyMemory<byte> seed,
        CancellationToken cancellationToken) =>
        Task.FromResult(_generator.GenerateResponse(_activeBootloaderId, seed.Span, _keyBootloaderId));
}

/// <summary>Authorizes the programming session (27 11/12) via a standard UDS SecurityAccess exchange.</summary>
public sealed class SecurityAccessProgrammingAuthorization(SecurityAccessClient client) : IProgrammingSessionAuthorization
{
    public Task AuthorizeAsync(CancellationToken cancellationToken) =>
        client.UnlockAsync(SecurityAccessLevel.Programming, cancellationToken);
}

/// <summary>Authorizes the coding session (27 01/02) via a standard UDS SecurityAccess exchange.</summary>
public sealed class SecurityAccessCodingAuthorization(SecurityAccessClient client) : ICodingSessionAuthorization
{
    public Task AuthorizeAsync(CancellationToken cancellationToken) =>
        client.UnlockAsync(SecurityAccessLevel.Coding, cancellationToken);
}
