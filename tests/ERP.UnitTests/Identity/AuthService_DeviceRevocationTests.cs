using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using ERP.Application.Abstractions.Identity.Contracts;
using ERP.Identity.Abstractions;
using ERP.Identity.Abstractions.Persistence;
using ERP.Identity.Configuration;
using ERP.Identity.Entities;
using ERP.Identity.Persistence;
using ERP.Identity.Services;
using ERP.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace ERP.UnitTests.Identity;

/// <summary>
/// B1 — revocation-only endpoint, service level (EF InMemory, REAL TokenService so every proof is
/// a genuinely signed JWT). Pins the proof policy: signed-pair binding, user/tenant/JTI/family
/// binding, the bounded consumed-proof window, idempotency, no credential issuance, uniform
/// rejection, and the UNCONFIRMED / NOT-APPLIED outcomes. Real-provider concurrency is in
/// RealProvider_DeviceRevocationTests.
/// </summary>
public class AuthService_DeviceRevocationTests : AuthServiceTestBase
{
    private const string InvalidProof = "Auth.InvalidRevocationProof";
    private readonly TokenService _tokens = new(Options.Create(TestJwtSettings));

    private AuthService NewService(IMasterUnitOfWork? uow = null, IUserSessionRepository? sessions = null) => new(
        new UserRepository(Context), sessions ?? new UserSessionRepository(Context), new UserPasswordHistoryRepository(Context),
        new TenantRepository(Context), uow ?? new MasterUnitOfWork(Context), _tokens, TestRefreshTokenHasher,
        EmailServiceMock.Object, Options.Create(TestJwtSettings), Options.Create(TestRefreshTokenSettings),
        NullLogger<AuthService>.Instance);

    private async Task<LoginResponse> LoginAsync(string userName = "testuser", string tenant = "ABC")
    {
        var r = await NewService().LoginAsync(new LoginRequest(userName, "Password@123"), tenant);
        Assert.True(r.IsSuccess, r.IsFailure ? r.Error.Code : null);
        return r.Value;
    }

    private Task<Result> RevokeAsync(string access, string refresh, AuthService? svc = null) =>
        (svc ?? NewService()).RevokeDeviceSessionAsync(new RevokeSessionRequest(access, refresh));

    private Task<Result> RevokeAsync(LoginResponse pair, AuthService? svc = null) => RevokeAsync(pair.AccessToken, pair.RefreshToken, svc);

    private async Task<UserSession> SessionOfAsync(string refreshToken)
    {
        var hash = TestRefreshTokenHasher.Hash(refreshToken);
        return await Context.Set<UserSession>().AsNoTracking().SingleAsync(s => s.RefreshTokenHash == hash);
    }

    private async Task<UserSession> FamilyAsync(Guid id) =>
        await Context.Set<UserSession>().AsNoTracking().SingleAsync(s => s.Id == id);

    private static string JtiOf(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token).Id;

    private static Claim[] ClaimsOf(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token).Claims
        .Where(c => c.Type is not ("exp" or "nbf" or "iat" or "iss" or "aud")).ToArray();

    private static string Mint(IEnumerable<Claim> claims, DateTime? expires, string? key = null,
        string alg = SecurityAlgorithms.HmacSha256, string? issuer = null, string? audience = null, bool unsigned = false)
    {
        var creds = unsigned ? null
            : new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key ?? TestJwtSettings.SecretKey)), alg);
        var token = new JwtSecurityToken(issuer ?? TestJwtSettings.Issuer, audience ?? TestJwtSettings.Audience,
            claims, notBefore: null, expires: expires, signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <summary>Same claims as <paramref name="token"/>, with selected claims replaced, re-signed with OUR key.</summary>
    private static string Resign(string token, DateTime? expires = null, params (string Type, string? Value)[] replace)
    {
        var claims = ClaimsOf(token).Where(c => replace.All(r => r.Type != c.Type)).ToList();
        claims.AddRange(replace.Where(r => r.Value is not null).Select(r => new Claim(r.Type, r.Value!)));
        return Mint(claims, expires ?? DateTime.UtcNow.AddMinutes(30));
    }

    private Task<int> ConsumedCountAsync() => Context.Set<ConsumedRefreshToken>().CountAsync();

    private async Task AgeConsumedAsync(string consumedRefresh, TimeSpan age, DateTime? retainUntil = null)
    {
        var hash = TestRefreshTokenHasher.Hash(consumedRefresh);
        var row = await Context.Set<ConsumedRefreshToken>().SingleAsync(c => c.TokenHash == hash);
        row.ConsumedAt = DateTime.UtcNow - age;
        if (retainUntil is not null) row.RetainUntil = retainUntil.Value;
        await Context.SaveChangesAsync();
    }

    private async Task AssertLiveAsync(LoginResponse pair)
    {
        var s = await SessionOfAsync(pair.RefreshToken);
        Assert.False(s.IsRevoked);
        Assert.True(await IsJtiActiveAsync(JtiOf(pair.AccessToken)));
    }

    // ═══ current pair ═══════════════════════════════════════════════════════

    [Fact]
    public async Task CurrentPair_RevokesThatFamilyOnly_AndIssuesNothing()
    {
        await SeedUserWithRoleAsync();
        var device1 = await LoginAsync();
        var device2 = await LoginAsync();
        var before = await SessionOfAsync(device1.RefreshToken);
        var consumedBefore = await ConsumedCountAsync();

        var result = await RevokeAsync(device1);

        Assert.True(result.IsSuccess);
        var after = await FamilyAsync(before.Id);
        Assert.True(after.IsRevoked);
        Assert.Equal(AuthService.DeviceRevokedReason, after.RevokedReason);
        Assert.Equal(before.RotationVersion + 1, after.RotationVersion);
        Assert.Equal(before.RefreshTokenHash, after.RefreshTokenHash);   // nothing rotated
        Assert.Equal(before.AccessTokenJti, after.AccessTokenJti);
        Assert.Equal(consumedBefore, await ConsumedCountAsync());       // no history written
        Assert.False(await IsJtiActiveAsync(JtiOf(device1.AccessToken)));
        await AssertLiveAsync(device2);                                   // other device untouched
        Assert.True((await NewService().RefreshTokenAsync(new RefreshTokenRequest(device1.AccessToken, device1.RefreshToken), "ABC")).IsFailure);
    }

    [Fact]
    public async Task ExpiredSignedJwt_WithMatchingCurrentProof_Revokes()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var expired = Resign(pair.AccessToken, expires: DateTime.UtcNow.AddHours(-3));
        Assert.True(new JwtSecurityTokenHandler().ReadJwtToken(expired).ValidTo < DateTime.UtcNow);

        Assert.True((await RevokeAsync(expired, pair.RefreshToken)).IsSuccess);
        Assert.True((await SessionOfAsync(pair.RefreshToken)).IsRevoked);
    }

    [Fact]
    public async Task Jwt_ExpiredLongerThanAbsoluteLifetime_Rejected()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var ancient = Resign(pair.AccessToken, expires: DateTime.UtcNow.AddDays(-(TestJwtSettings.RefreshTokenExpirationDays + 1)));

        Assert.Equal(InvalidProof, (await RevokeAsync(ancient, pair.RefreshToken)).Error.Code);
        await AssertLiveAsync(pair);
    }

    // ═══ JWT validation ═════════════════════════════════════════════════════

    public static TheoryData<string> BadTokenKinds => new()
    {
        "wrong-key", "wrong-issuer", "wrong-audience", "alg-none", "no-exp", "tampered-payload", "garbage", "empty",
    };

    [Theory]
    [MemberData(nameof(BadTokenKinds))]
    public async Task InvalidAccessToken_Rejected_Uniformly_NothingRevoked(string kind)
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var claims = ClaimsOf(pair.AccessToken);
        var exp = DateTime.UtcNow.AddMinutes(30);

        var token = kind switch
        {
            "wrong-key" => Mint(claims, exp, key: "another-secret-key-of-32-chars-min!!"),
            "wrong-issuer" => Mint(claims, exp, issuer: "evil-issuer"),
            "wrong-audience" => Mint(claims, exp, audience: "evil-audience"),
            "alg-none" => Mint(claims, exp, unsigned: true),
            "no-exp" => Mint(claims, expires: null),
            "tampered-payload" => TamperPayload(pair.AccessToken),
            "garbage" => "not.a.jwt",
            _ => "",
        };

        var result = await RevokeAsync(token, pair.RefreshToken);

        Assert.True(result.IsFailure);
        Assert.Equal(InvalidProof, result.Error.Code);
        Assert.Equal("Invalid revocation proof.", result.Error.Message);
        await AssertLiveAsync(pair);
    }

    private static string TamperPayload(string jwt)
    {
        var parts = jwt.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1]));
        payload = payload.TrimEnd().TrimEnd('}') + ",\"role\":\"Admin\"}"; // any change breaks the signature
        return $"{parts[0]}.{Base64UrlEncoder.Encode(payload)}.{parts[2]}";
    }

    [Fact]
    public void TokenValidation_PinsHs256_EvenWithTheCorrectKey()
    {
        // A key long enough for HS512, so the ONLY difference between the two tokens is the algorithm.
        var key = new string('k', 80);
        var settings = new JwtSettings { SecretKey = key, Issuer = "i", Audience = "a", AccessTokenExpirationMinutes = 60, RefreshTokenExpirationDays = 7 };
        var svc = new TokenService(Options.Create(settings));
        Claim[] claims = [new("sub", Guid.NewGuid().ToString()), new("jti", "j"), new("tenant_id", "ABC")];

        string Make(string alg) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("i", "a", claims, null,
            DateTime.UtcNow.AddMinutes(-5), new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), alg)));

        Assert.NotNull(svc.ValidateRevocationProofToken(Make(SecurityAlgorithms.HmacSha256))); // control: expired HS256 is fine
        Assert.Null(svc.ValidateRevocationProofToken(Make(SecurityAlgorithms.HmacSha512)));
        Assert.Null(svc.ValidateRevocationProofToken(Make(SecurityAlgorithms.HmacSha384)));
    }

    [Theory]
    [InlineData("jti")]
    [InlineData("sub")]
    [InlineData("tenant_id")]
    public async Task SignedToken_MissingRequiredClaim_Rejected(string missing)
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();

        var token = Resign(pair.AccessToken, null, (missing, null));

        Assert.Equal(InvalidProof, (await RevokeAsync(token, pair.RefreshToken)).Error.Code);
        await AssertLiveAsync(pair);
    }

    [Fact]
    public async Task SignedToken_WrongJti_ForCurrentRefreshToken_Rejected_NothingRevoked()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();

        var token = Resign(pair.AccessToken, null, ("jti", Guid.NewGuid().ToString()));

        Assert.Equal(InvalidProof, (await RevokeAsync(token, pair.RefreshToken)).Error.Code);
        await AssertLiveAsync(pair); // unlike /refresh, a mismatched pair revokes nothing here
    }

    [Fact]
    public async Task MixedPair_SameUser_TwoDevices_Rejected_NeitherRevoked()
    {
        await SeedUserWithRoleAsync();
        var a = await LoginAsync();
        var b = await LoginAsync();

        Assert.Equal(InvalidProof, (await RevokeAsync(a.AccessToken, b.RefreshToken)).Error.Code);
        await AssertLiveAsync(a);
        await AssertLiveAsync(b);
    }

    [Fact]
    public async Task OversizedTokens_Rejected_BeforeAnyWork()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();

        Assert.Equal(InvalidProof, (await RevokeAsync(new string('a', AuthService.MaxRevocationAccessTokenLength + 1), pair.RefreshToken)).Error.Code);
        Assert.Equal(InvalidProof, (await RevokeAsync(pair.AccessToken, new string('a', AuthService.MaxRevocationRefreshTokenLength + 1))).Error.Code);
        Assert.Equal(InvalidProof, (await RevokeAsync(pair.AccessToken, "")).Error.Code);
        await AssertLiveAsync(pair);
    }

    // ═══ user / tenant binding ══════════════════════════════════════════════

    [Fact]
    public async Task WrongUser_OwnSignedJwt_PlusVictimRefreshToken_Rejected()
    {
        await SeedUserWithRoleAsync();
        var victim = await LoginAsync();

        // Attacker: another member of the same tenant with their own genuine session.
        var attacker = CreateTestUser("attacker");
        await Context.Set<AppUser>().AddAsync(attacker);
        var tenant = await Context.Set<Tenant>().SingleAsync();
        await Context.Set<UserTenant>().AddAsync(new UserTenant { UserId = attacker.Id, TenantId = tenant.Id, IsActive = true });
        await Context.SaveChangesAsync();
        var own = await LoginAsync("attacker");

        Assert.Equal(InvalidProof, (await RevokeAsync(own.AccessToken, victim.RefreshToken)).Error.Code);
        // Even a token re-signed (insider/bug) with the victim's JTI but the attacker's sub fails:
        var forgedSub = Resign(victim.AccessToken, null, ("sub", attacker.Id.ToString()));
        Assert.Equal(InvalidProof, (await RevokeAsync(forgedSub, victim.RefreshToken)).Error.Code);
        await AssertLiveAsync(victim);
        await AssertLiveAsync(own);
    }

    [Fact]
    public async Task CrossTenant_TenantClaimForAnotherTenant_Rejected()
    {
        var (user, _, _, _) = await SeedUserWithRoleAsync();
        var other = CreateTestTenant("XYZ");
        await Context.Set<Tenant>().AddAsync(other);
        await Context.Set<UserTenant>().AddAsync(new UserTenant { UserId = user.Id, TenantId = other.Id, IsActive = true });
        await Context.SaveChangesAsync();

        var inAbc = await LoginAsync(tenant: "ABC");
        var inXyz = await LoginAsync(tenant: "XYZ");

        // Session from ABC, token claiming XYZ (and XYZ's id form): rejected, nothing revoked.
        Assert.Equal(InvalidProof, (await RevokeAsync(Resign(inAbc.AccessToken, null, ("tenant_id", "XYZ")), inAbc.RefreshToken)).Error.Code);
        Assert.Equal(InvalidProof, (await RevokeAsync(Resign(inAbc.AccessToken, null, ("tenant_id", other.Id.ToString())), inAbc.RefreshToken)).Error.Code);
        // Unknown tenant: same uniform answer (no tenant enumeration).
        var unknown = await RevokeAsync(Resign(inAbc.AccessToken, null, ("tenant_id", "NOPE")), inAbc.RefreshToken);
        Assert.Equal(InvalidProof, unknown.Error.Code);
        // Cross-device across tenants: XYZ access token + ABC refresh token.
        Assert.Equal(InvalidProof, (await RevokeAsync(inXyz.AccessToken, inAbc.RefreshToken)).Error.Code);

        await AssertLiveAsync(inAbc);
        await AssertLiveAsync(inXyz);

        // Each pair revokes only its own tenant's family.
        Assert.True((await RevokeAsync(inXyz)).IsSuccess);
        await AssertLiveAsync(inAbc);
    }

    [Fact]
    public async Task InactiveTenant_InactiveUser_RevokedMembership_DoNotBlockRevocation()
    {
        var (user, tenant, _, _) = await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        tenant.IsActive = false;
        user.IsActive = false;
        (await Context.Set<UserTenant>().SingleAsync()).IsActive = false;
        await Context.SaveChangesAsync();

        Assert.True((await RevokeAsync(pair)).IsSuccess);
        Assert.True((await SessionOfAsync(pair.RefreshToken)).IsRevoked);
    }

    // ═══ consumed proof and the bounded window ══════════════════════════════

    [Fact]
    public async Task ConsumedPair_WithinWindow_RevokesTheFamily_IncludingItsNewerPair()
    {
        await SeedUserWithRoleAsync();
        var old = await LoginAsync();
        var family = (await SessionOfAsync(old.RefreshToken)).Id;
        var rotated = await NewService().RefreshTokenAsync(new RefreshTokenRequest(old.AccessToken, old.RefreshToken), "ABC");
        Assert.True(rotated.IsSuccess);
        await AgeConsumedAsync(old.RefreshToken, TimeSpan.FromMinutes(TestRefreshTokenSettings.ConsumedProofWindowMinutes - 1));

        Assert.True((await RevokeAsync(old)).IsSuccess);

        var s = await FamilyAsync(family);
        Assert.True(s.IsRevoked);
        Assert.Equal(AuthService.DeviceRevokedReason, s.RevokedReason);
        Assert.False(await IsJtiActiveAsync(JtiOf(rotated.Value.AccessToken)));
        Assert.True((await NewService().RefreshTokenAsync(new RefreshTokenRequest(rotated.Value.AccessToken, rotated.Value.RefreshToken), "ABC")).IsFailure);
    }

    [Fact]
    public async Task ConsumedPair_JustConsumed_InsideDuplicateWindow_IsAcceptedProof()
    {
        await SeedUserWithRoleAsync();
        var old = await LoginAsync();
        var rotated = await NewService().RefreshTokenAsync(new RefreshTokenRequest(old.AccessToken, old.RefreshToken), "ABC");

        Assert.True((await RevokeAsync(old)).IsSuccess); // an explicit revocation is intended, not a retry
        Assert.False(await IsJtiActiveAsync(JtiOf(rotated.Value.AccessToken)));
    }

    [Fact]
    public async Task ConsumedPair_BeyondWindow_Rejected_FamilyStaysLive_ReuseDetectionStillWorks()
    {
        await SeedUserWithRoleAsync();
        var old = await LoginAsync();
        var rotated = (await NewService().RefreshTokenAsync(new RefreshTokenRequest(old.AccessToken, old.RefreshToken), "ABC")).Value;
        await AgeConsumedAsync(old.RefreshToken, TimeSpan.FromMinutes(TestRefreshTokenSettings.ConsumedProofWindowMinutes + 1));

        Assert.Equal(InvalidProof, (await RevokeAsync(old)).Error.Code);
        await AssertLiveAsync(rotated);

        // Revocation did not weaken 03A replay detection: the same old pair on /refresh is reuse.
        Assert.True((await NewService().RefreshTokenAsync(new RefreshTokenRequest(old.AccessToken, old.RefreshToken), "ABC")).IsFailure);
        Assert.Equal("RefreshTokenReuse", (await SessionOfAsync(rotated.RefreshToken)).RevokedReason);
    }

    [Fact]
    public async Task ConsumedPair_PastRetainUntil_Rejected()
    {
        await SeedUserWithRoleAsync();
        var old = await LoginAsync();
        var rotated = (await NewService().RefreshTokenAsync(new RefreshTokenRequest(old.AccessToken, old.RefreshToken), "ABC")).Value;
        await AgeConsumedAsync(old.RefreshToken, TimeSpan.FromMinutes(1), retainUntil: DateTime.UtcNow.AddSeconds(-1));

        Assert.Equal(InvalidProof, (await RevokeAsync(old)).Error.Code);
        await AssertLiveAsync(rotated);
    }

    [Fact]
    public async Task ConsumedDigest_WithWrongJti_Rejected()
    {
        await SeedUserWithRoleAsync();
        var old = await LoginAsync();
        var rotated = (await NewService().RefreshTokenAsync(new RefreshTokenRequest(old.AccessToken, old.RefreshToken), "ABC")).Value;

        // The NEW access token with the OLD refresh token: not the signed pair that was consumed.
        Assert.Equal(InvalidProof, (await RevokeAsync(rotated.AccessToken, old.RefreshToken)).Error.Code);
        await AssertLiveAsync(rotated);
    }

    [Fact]
    public async Task FamilyPastAbsoluteExpiry_Rejected()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var s = await Context.Set<UserSession>().SingleAsync();
        s.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await Context.SaveChangesAsync();

        Assert.Equal(InvalidProof, (await RevokeAsync(pair)).Error.Code);
        Assert.False((await SessionOfAsync(pair.RefreshToken)).IsRevoked);
    }

    [Fact]
    public async Task RevokedFamily_PastAbsoluteExpiry_StillIdempotentSuccess()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        Assert.True((await RevokeAsync(pair)).IsSuccess);
        var s = await Context.Set<UserSession>().SingleAsync();
        s.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await Context.SaveChangesAsync();

        Assert.True((await RevokeAsync(pair)).IsSuccess);
    }

    [Fact]
    public async Task ExhaustedConcurrencyRetries_ReportedNotApplied_NothingRevoked()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var conflicting = new AlwaysConflictingUnitOfWork(new MasterUnitOfWork(Context));

        var r = await RevokeAsync(pair, NewService(conflicting));

        Assert.Equal("Auth.RevocationNotApplied", r.Error.Code);
        Assert.Equal(5, conflicting.Attempts); // MaxRevocationAttempts, then gave up
        Assert.False((await SessionOfAsync(pair.RefreshToken)).IsRevoked);
    }

    /// <summary>Every save inside the revocation conflicts, as if another writer always moved the row first.</summary>
    private sealed class AlwaysConflictingUnitOfWork(IMasterUnitOfWork inner) : IMasterUnitOfWork
    {
        public int Attempts;

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Attempts);
            throw new DbUpdateConcurrencyException("simulated: row moved on");
        }

        public Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken cancellationToken = default)
            => inner.ExecuteInTransactionAsync(operation, cancellationToken);
    }

    // ═══ idempotency ════════════════════════════════════════════════════════

    [Fact]
    public async Task RepeatedRevocation_IsIdempotent_NoSecondWrite_ReasonKept()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();

        Assert.True((await RevokeAsync(pair)).IsSuccess);
        var first = await SessionOfAsync(pair.RefreshToken);
        for (var i = 0; i < 3; i++)
            Assert.True((await RevokeAsync(pair)).IsSuccess);
        var later = await SessionOfAsync(pair.RefreshToken);

        Assert.Equal(first.RotationVersion, later.RotationVersion);
        Assert.Equal(first.RevokedAt, later.RevokedAt);
        Assert.Equal(AuthService.DeviceRevokedReason, later.RevokedReason);
    }

    [Fact]
    public async Task AlreadyRevokedByOtherCause_ValidProof_Success_OriginalReasonKept()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        Assert.True((await NewService().LogoutAsync((await SessionOfAsync(pair.RefreshToken)).UserId, pair.RefreshToken)).IsSuccess);

        Assert.True((await RevokeAsync(pair)).IsSuccess);
        Assert.Equal("Logout", (await SessionOfAsync(pair.RefreshToken)).RevokedReason);
    }

    // ═══ stolen / malicious old-pair DoS scenarios ══════════════════════════

    [Fact]
    public async Task StolenOldPair_OfOneDevice_CannotRevokeAnotherDeviceOfTheSameUser()
    {
        await SeedUserWithRoleAsync();
        var laptop = await LoginAsync();
        var phone = await LoginAsync();
        var laptopNow = (await NewService().RefreshTokenAsync(new RefreshTokenRequest(laptop.AccessToken, laptop.RefreshToken), "ABC")).Value;

        // The stolen (consumed) laptop pair can only ever reach the laptop family.
        Assert.True((await RevokeAsync(laptop)).IsSuccess);
        Assert.False(await IsJtiActiveAsync(JtiOf(laptopNow.AccessToken)));
        await AssertLiveAsync(phone);
        // Combining it with the phone's refresh token fails.
        Assert.Equal(InvalidProof, (await RevokeAsync(laptop.AccessToken, phone.RefreshToken)).Error.Code);
        await AssertLiveAsync(phone);
    }

    [Fact]
    public async Task FloodOfInvalidProofs_WritesNothing()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var before = await SessionOfAsync(pair.RefreshToken);
        var counting = new CountingUnitOfWork(new MasterUnitOfWork(Context));
        var svc = NewService(counting);

        for (var i = 0; i < 50; i++)
        {
            var random = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
            Assert.Equal(InvalidProof, (await RevokeAsync(pair.AccessToken, random, svc)).Error.Code);
            Assert.Equal(InvalidProof, (await RevokeAsync(Mint(ClaimsOf(pair.AccessToken), DateTime.UtcNow.AddHours(1), key: "attacker-key-attacker-key-attacker-key"), pair.RefreshToken, svc)).Error.Code);
        }

        Assert.Equal(0, counting.Saves);
        Assert.Equal(0, counting.Transactions);
        Assert.Equal(before.RotationVersion, (await SessionOfAsync(pair.RefreshToken)).RotationVersion);
    }

    // ═══ outcomes ═══════════════════════════════════════════════════════════

    [Fact]
    public async Task CommitOutcomeUnknown_ReportedUnconfirmed_RetryIsIdempotent()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();

        var r = await RevokeAsync(pair, NewService(new CommitThenThrowUnitOfWork(new MasterUnitOfWork(Context))));

        Assert.Equal("Auth.RevocationUnconfirmed", r.Error.Code);
        Assert.True((await SessionOfAsync(pair.RefreshToken)).IsRevoked); // it did commit
        Assert.True((await RevokeAsync(pair)).IsSuccess);                // retry: confirmed
    }

    [Fact]
    public async Task FailureBeforeCommit_ReportedNotApplied_NothingRevoked()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();

        var r = await RevokeAsync(pair, NewService(new FailBeforeCommitUnitOfWork()));

        Assert.Equal("Auth.RevocationNotApplied", r.Error.Code);
        await AssertLiveAsync(pair);
    }

    [Fact]
    public async Task DatabaseFailure_DuringProofLookup_ReportedNotApplied()
    {
        await SeedUserWithRoleAsync();
        var pair = await LoginAsync();
        var sessions = new Mock<IUserSessionRepository>();
        sessions.Setup(s => s.FindByRefreshTokenHashAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("simulated", new TimeoutException("simulated")));

        var r = await RevokeAsync(pair, NewService(sessions: sessions.Object));

        Assert.Equal("Auth.RevocationNotApplied", r.Error.Code);
        await AssertLiveAsync(pair);
    }

    // ═══ settings ═══════════════════════════════════════════════════════════

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(RefreshTokenSettings.MaxConsumedProofWindowMinutes + 1)]
    public void Settings_ConsumedProofWindowOutOfRange_FailClosed(int minutes) =>
        Assert.Throws<InvalidOperationException>(() => RefreshTokenSettings.Validate(new RefreshTokenSettings
        {
            HmacKey = TestRefreshTokenSettings.HmacKey, DuplicateWindowSeconds = 10, ConsumedProofWindowMinutes = minutes,
        }));

    [Fact]
    public void Settings_DefaultConsumedProofWindow_Is60Minutes() =>
        Assert.Equal(60, new RefreshTokenSettings().ConsumedProofWindowMinutes);

    /// <summary>Counts writes; used to prove invalid proofs never reach the database write path.</summary>
    private sealed class CountingUnitOfWork(IMasterUnitOfWork inner) : IMasterUnitOfWork
    {
        public int Saves;
        public int Transactions;

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Saves);
            return inner.SaveChangesAsync(cancellationToken);
        }

        public Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Transactions);
            return inner.ExecuteInTransactionAsync(operation, cancellationToken);
        }
    }
}
