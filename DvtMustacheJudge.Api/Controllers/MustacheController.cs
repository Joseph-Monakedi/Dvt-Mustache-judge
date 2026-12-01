using DvtMustacheJudge.Api.Data;
using DvtMustacheJudge.Api.Models;
using DvtMustacheJudge.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DvtMustacheJudge.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MustacheController : ControllerBase
{
    private static readonly object _leaderboardCacheLock = new();
    private static List<MustacheEntry>? _cachedVisibleEntries;
    private static decimal _cachedTotalFundsRaisedZar;
    private static DateTime _leaderboardCacheExpiresAtUtc = DateTime.MinValue;

    public static void InvalidateLeaderboardCache()
    {
        lock (_leaderboardCacheLock)
        {
            _cachedVisibleEntries = null;
            _leaderboardCacheExpiresAtUtc = DateTime.MinValue;
        }
    }

    private readonly AppDbContext _dbContext;
    private readonly IImageStorageService _storageService;
    private readonly IGeminiJudgeService _geminiService;
    private readonly IContentModerationService _moderationService;
    private readonly IApiRateLimiter _rateLimiter;
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly ITokenService _tokenService;
    private readonly ILogger<MustacheController> _logger;
    private readonly IJudgingRetryService? _retryService;

    public MustacheController(
        AppDbContext dbContext,
        IImageStorageService storageService,
        IGeminiJudgeService geminiService,
        IContentModerationService moderationService,
        IApiRateLimiter rateLimiter,
        IWebHostEnvironment environment,
        IConfiguration configuration,
        ITokenService tokenService,
        ILogger<MustacheController> logger,
        IJudgingRetryService? retryService = null)
    {
        _dbContext = dbContext;
        _storageService = storageService;
        _geminiService = geminiService;
        _moderationService = moderationService;
        _rateLimiter = rateLimiter;
        _environment = environment;
        _configuration = configuration;
        _tokenService = tokenService;
        _logger = logger;
        _retryService = retryService;
    }

    private const string SubmissionsLockedMessage =
        "Movember 2026 has ended and the official leaderboard winners have been locked in! New entries are now closed.";

    private bool AreSubmissionsLocked()
    {
        var envVal = Environment.GetEnvironmentVariable("SUBMISSIONS_LOCKED");
        if (!string.IsNullOrWhiteSpace(envVal) && bool.TryParse(envVal, out var envLocked))
        {
            return envLocked;
        }

        var cfgVal = _configuration["Competition:SubmissionsLocked"];
        if (!string.IsNullOrWhiteSpace(cfgVal) && bool.TryParse(cfgVal, out var cfgLocked))
        {
            return cfgLocked;
        }

        // Movember has ended and winners are locked in by default
        return true;
    }

    /// <summary>
    /// Judge a contestant's mustache photo and persist the verdict.
    /// </summary>
    [HttpPost("judge")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(JudgeResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Judge([FromForm] JudgeRequestDto request, CancellationToken cancellationToken = default)
    {
        if (AreSubmissionsLocked())
        {
            _logger.LogInformation("Blocked new mustache submission because Movember leaderboards are locked.");
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = SubmissionsLockedMessage,
                submissionsLocked = true
            });
        }
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length < 2)
        {
            return BadRequest(new { error = "Contestant name is required and must be at least 2 characters." });
        }

        if (request.Name.Length > 50)
        {
            return BadRequest(new { error = "Contestant name must not exceed 50 characters." });
        }

        // 1. Moderate Contestant Name for vulgarity, NSFW, or profanity
        var nameModeration = _moderationService.CheckName(request.Name);
        if (!nameModeration.IsAppropriate)
        {
            _logger.LogWarning("Submission denied due to inappropriate or vulgar name: '{Name}'", request.Name);
            return BadRequest(new { error = $"Submission rejected: Contestant name contains inappropriate or vulgar language. ({nameModeration.Reason})" });
        }

        if (request.Image == null || request.Image.Length == 0)
        {
            return BadRequest(new { error = "Contestant image is required." });
        }

        if (request.Image.Length > 8 * 1024 * 1024)
        {
            return BadRequest(new { error = "Image file size exceeds the 8MB limit." });
        }

        var allowedExtensions = new[] { ".jpg", ".jpeg", ".png", ".webp" };
        var ext = Path.GetExtension(request.Image.FileName).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !allowedExtensions.Contains(ext))
        {
            if (!request.Image.ContentType.StartsWith("image/"))
            {
                return BadRequest(new { error = "Invalid image format. Allowed formats: JPEG, PNG, WebP." });
            }
        }

        try
        {
            // 1. Must be authenticated to enter contest
            Guid? authenticatedUserId = null;
            var authHeader = Request.Headers.Authorization.ToString();
            if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = authHeader.Substring("Bearer ".Length).Trim();
                var payload = _tokenService.ValidateToken(token);
                if (payload != null)
                {
                    authenticatedUserId = payload.UserId;
                }
            }

            if (!authenticatedUserId.HasValue)
            {
                return Unauthorized(new { error = "Please sign in or register to enter the mustache contest." });
            }

            var user = await _dbContext.Users.FindAsync(authenticatedUserId.Value);
            if (user == null)
            {
                return Unauthorized(new { error = "Contestant account not found. Please register or sign in again." });
            }
            ArgumentNullException.ThrowIfNull(user);

            var contestantName = !string.IsNullOrWhiteSpace(request.Name) ? request.Name.Trim() : user.FullName;

            var isUserCreative = user != null && (
                string.Equals(user.PreferredCompetition, "CreativeMustache", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.PreferredCompetition, "CrazyHair", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.PreferredCompetition, "Creative", StringComparison.OrdinalIgnoreCase));

            var isRequestCreative = !string.IsNullOrWhiteSpace(request.CompetitionType) && (
                string.Equals(request.CompetitionType, "CreativeMustache", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.CompetitionType, "Creative", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.CompetitionType, "CrazyHair", StringComparison.OrdinalIgnoreCase));

            // Contestants can only enter the track they signed up for at registration (or switched to in the dashboard)
            bool isCreative = user != null 
                ? isUserCreative 
                : (!string.IsNullOrWhiteSpace(request.CompetitionType) && (
                    string.Equals(request.CompetitionType, "CreativeMustache", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(request.CompetitionType, "Creative", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(request.CompetitionType, "CrazyHair", StringComparison.OrdinalIgnoreCase)));
            var competitionType = isCreative ? "CreativeMustache" : "Mustache";

            string? cleanShaveUrl = user?.CleanShaveImageUrl;
            byte[]? cleanShaveBytes = null;
            string? cleanShaveMime = null;

            // Check if contestant submitted a clean shave baseline image in this request (only relevant for mustache growers)
            if (request.CleanShaveImage != null && request.CleanShaveImage.Length > 0)
            {
                using var cMs = new MemoryStream();
                await request.CleanShaveImage.CopyToAsync(cMs, cancellationToken);
                cleanShaveBytes = cMs.ToArray();
                cleanShaveMime = request.CleanShaveImage.ContentType;

                using var vStream = new MemoryStream(cleanShaveBytes);
                CleanShaveVerificationResult vResult;
                try
                {
                    vResult = await _geminiService.VerifyCleanShaveAsync(vStream, cleanShaveMime, contestantName, cancellationToken);
                }
                catch (Exception ex) when (IsTransientGeminiException(ex, cancellationToken))
                {
                    _logger.LogWarning(ex, "Gemini AI unavailable (503/transient) during inline clean shave verification for '{Name}'. Saving baseline attempt using fallback verification.", contestantName);
                    vResult = GeminiJudgeService.GenerateFallbackCleanShaveResult(contestantName);
                }
                if (!vResult.IsAppropriate)
                {
                    return BadRequest(new { error = !string.IsNullOrWhiteSpace(vResult.InappropriateReason) ? $"Day 1 photo rejected: {vResult.InappropriateReason}" : "Day 1 clean shave photo rejected due to content policy violation." });
                }
                if (!vResult.HasFace)
                {
                    return BadRequest(new { error = !string.IsNullOrWhiteSpace(vResult.Feedback) ? vResult.Feedback : "No human face detected in Day 1 clean shave photo." });
                }
                if (!vResult.IsCleanShaven)
                {
                    return BadRequest(new { error = !string.IsNullOrWhiteSpace(vResult.Feedback) ? vResult.Feedback : "Day 1 baseline photo must be clean-shaven. Please shave and try again." });
                }

                using var cUploadMs = new MemoryStream(cleanShaveBytes);
                var cUpload = await _storageService.UploadImageAsync(cUploadMs, request.CleanShaveImage.FileName, cleanShaveMime);
                cleanShaveUrl = cUpload.ImageUrl;
                if (user != null)
                {
                    user.CleanShaveImageUrl = cleanShaveUrl;
                    user.CleanShaveUploadedAt = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
            }

            // Gating: Natural mustache growers MUST have a Day 1 clean shave photo saved
            if (!isCreative && string.IsNullOrWhiteSpace(cleanShaveUrl))
            {
                return BadRequest(new { error = "You must first take and submit your Day 1 Clean Shave baseline photo before entering mustache contest photos." });
            }

            // If cleanShaveBytes is null, load baseline photo (supports remote Cloudinary/HTTP URLs and local disk)
            if (cleanShaveBytes == null && !string.IsNullOrWhiteSpace(cleanShaveUrl))
            {
                var loaded = await LoadImageBytesAsync(cleanShaveUrl);
                cleanShaveBytes = loaded.bytes;
                cleanShaveMime = loaded.contentType;

                if (cleanShaveBytes != null && cleanShaveBytes.Length > 0)
                {
                    _logger.LogInformation("Successfully loaded Day 1 clean shave baseline ({Bytes} bytes, mime: {Mime}) from {Url} for contestant '{Name}'.",
                        cleanShaveBytes.Length, cleanShaveMime, cleanShaveUrl, contestantName);
                }
                else
                {
                    _logger.LogWarning("Failed to load Day 1 clean shave baseline photo from {Url} for contestant '{Name}'.", cleanShaveUrl, contestantName);
                }
            }

            // Read image into a reusable byte array for in-memory moderation and judging
            byte[] imageBytes;
            using (var memoryStream = new MemoryStream())
            {
                await request.Image.CopyToAsync(memoryStream, cancellationToken);
                imageBytes = memoryStream.ToArray();
            }

            // 2. Call Gemini AI judge for vision analysis & NSFW/vulgarity detection FIRST (queues if rate limited)
            GeminiJudgeResult judgeResult;
            bool deferredForBackgroundRetry = false;
            using (var aiStream = new MemoryStream(imageBytes))
            using (var csStream = cleanShaveBytes != null ? new MemoryStream(cleanShaveBytes) : null)
            {
                try
                {
                    judgeResult = await _geminiService.JudgeMustacheAsync(
                        aiStream,
                        request.Image.ContentType,
                        contestantName,
                        csStream,
                        cleanShaveMime,
                        competitionType,
                        cancellationToken);
                }
                catch (Exception ex) when (IsTransientGeminiException(ex, cancellationToken))
                {
                    deferredForBackgroundRetry = true;
                    _logger.LogWarning(
                        ex,
                        "Gemini AI returned transient error ({Message}) for contestant '{Name}'. Saving attempt in backend with provisional score and queueing exponential backoff retry.",
                        ex.Message,
                        contestantName);

                    judgeResult = GeminiJudgeService.GenerateFallbackVerdict(contestantName, cleanShaveBytes != null);
                    if (isCreative)
                    {
                        judgeResult.InnovationScore = 7;
                        judgeResult.DedicationScore = 7;
                        judgeResult.FunninessScore = 7;
                    }
                }
            }

            // 2.5 Check for Prompt or SQL injection attempts
            bool isInjection = InjectionDetector.IsInjectionAttempt(contestantName, out _) ||
                               (judgeResult.InappropriateReason?.Contains("injection", StringComparison.OrdinalIgnoreCase) == true) ||
                               (judgeResult.Roast?.Contains("injection", StringComparison.OrdinalIgnoreCase) == true && !isCreative);

            if (isInjection)
            {
                if (isCreative)
                {
                    _logger.LogInformation("Creative injection concept submitted for '{Name}'. Scoring in Creative Mustache Challenge.", contestantName);
                    InjectionDetector.ApplyCreativeChallengeInjection(judgeResult);
                }
                else
                {
                    _logger.LogWarning("Prompt or SQL injection attempt rejected in Main Challenge for '{Name}'.", contestantName);
                    InjectionDetector.RejectMainChallengeInjection(judgeResult);
                }
            }

            // 3. Moderate Image: Deny if NSFW, nudity, vulgar gestures, prompt injection or inappropriate content detected
            if (!judgeResult.IsAppropriate)
            {
                _logger.LogWarning("Submission denied due to policy violation for contestant '{Name}': {Reason}",
                    contestantName, judgeResult.InappropriateReason);
                // The image stream was in-memory only and is NEVER uploaded to storage or persisted in the DB.
                return BadRequest(new { error = $"Submission rejected: {judgeResult.InappropriateReason ?? "Content policy violation"}" });
            }

            // 4. Upload image to storage ONLY AFTER both name and photo are verified appropriate
            string imageUrl;
            string thumbnailUrl;
            using (var uploadStream = new MemoryStream(imageBytes))
            {
                var uploadResult = await _storageService.UploadImageAsync(
                    uploadStream,
                    request.Image.FileName,
                    request.Image.ContentType);

                imageUrl = uploadResult.ImageUrl;
                thumbnailUrl = uploadResult.ThumbnailUrl;
            }

            try
            {
                var calculatedGrowthScore = judgeResult.GrowthScore > 0 
                    ? Math.Clamp(judgeResult.GrowthScore, 0, 100)
                    : (cleanShaveUrl != null ? Math.Clamp(judgeResult.OverallScore, 10, 100) : 0);

                var calculatedGrowthAnalysis = !string.IsNullOrWhiteSpace(judgeResult.GrowthAnalysis)
                    ? judgeResult.GrowthAnalysis
                    : (cleanShaveUrl != null ? $"Measured transformation from Day 1 Clean Shave! Growth progressed into a solid {judgeResult.StyleCategory}." : null);

                var finalCompetitionType = (isCreative || isUserCreative) ? "CreativeMustache" : "Mustache";

                // 5. Save entry to database
                var entry = new MustacheEntry
                {
                    Id = Guid.NewGuid(),
                    ContestantName = contestantName,
                    ImageUrl = imageUrl,
                    ThumbnailUrl = thumbnailUrl,
                    CleanShaveImageUrl = cleanShaveUrl,
                    CompetitionType = finalCompetitionType,
                    GrowthScore = calculatedGrowthScore,
                    GrowthAnalysis = calculatedGrowthAnalysis,
                    IsSamePerson = judgeResult.IsSamePerson,
                    IdentityMatchReason = judgeResult.IdentityMatchReason,
                    OverallScore = Math.Clamp(judgeResult.OverallScore, 0, 100),
                    DensityScore = Math.Clamp(judgeResult.DensityScore, 0, 10),
                    SymmetryScore = Math.Clamp(judgeResult.SymmetryScore, 0, 10),
                    SwaggerScore = Math.Clamp(judgeResult.SwaggerScore, 0, 10),
                    IsWoodenSpoon = false,
                    WoodenSpoonReason = null,
                    InnovationScore = Math.Clamp(judgeResult.InnovationScore, 0, 10),
                    DedicationScore = Math.Clamp(judgeResult.DedicationScore, 0, 10),
                    FunninessScore = Math.Clamp(judgeResult.FunninessScore, 0, 10),
                    MustacheTitle = string.IsNullOrWhiteSpace(judgeResult.MustacheTitle)
                        ? (isCreative ? "The Crafty Maestro" : (judgeResult.OverallScore == 0 ? "Follicle 404" : "The Bristle Contender"))
                        : judgeResult.MustacheTitle,
                    StyleCategory = string.IsNullOrWhiteSpace(judgeResult.StyleCategory)
                        ? "Other"
                        : judgeResult.StyleCategory,
                    RoastCommentary = judgeResult.Roast ?? string.Empty,
                    CelebrityTwin = judgeResult.CelebrityTwin,
                    VerdictBadge = string.IsNullOrWhiteSpace(judgeResult.VerdictBadge)
                        ? (isCreative ? "Craft Follicle Hero" : (judgeResult.OverallScore == 0 ? "Zero-Bristle Deficit" : "Certified Movember Hero"))
                        : judgeResult.VerdictBadge,
                    CreatedAt = DateTime.UtcNow,
                    IsHidden = false,
                    UserId = authenticatedUserId
                };

                _dbContext.MustacheEntries.Add(entry);
                await _dbContext.SaveChangesAsync(cancellationToken);
                InvalidateLeaderboardCache();

                if (deferredForBackgroundRetry && _retryService != null)
                {
                    _retryService.Enqueue(new PendingJudgingAttempt
                    {
                        EntryId = entry.Id,
                        ContestantName = contestantName,
                        ImageUrl = entry.ImageUrl,
                        ImageMimeType = request.Image.ContentType ?? "image/jpeg",
                        CleanShaveImageUrl = cleanShaveUrl,
                        CleanShaveMimeType = cleanShaveMime,
                        CompetitionType = finalCompetitionType,
                        CreatedAtUtc = DateTime.UtcNow
                    });
                }

                var higherScoreExists = await _dbContext.MustacheEntries
                    .AnyAsync(
                        e => e.UserId == authenticatedUserId.Value && e.Id != entry.Id && !e.IsHidden && e.CompetitionType == finalCompetitionType && e.OverallScore > entry.OverallScore,
                        cancellationToken);
                bool isBest = !higherScoreExists;

                var responseDto = new JudgeResponseDto
                {
                    Id = entry.Id,
                    ContestantName = entry.ContestantName,
                    ImageUrl = entry.ImageUrl,
                    ThumbnailUrl = entry.ThumbnailUrl,
                    CleanShaveImageUrl = entry.CleanShaveImageUrl,
                    CompetitionType = entry.CompetitionType,
                    OverallScore = entry.OverallScore,
                    DensityScore = entry.DensityScore,
                    SymmetryScore = entry.SymmetryScore,
                    SwaggerScore = entry.SwaggerScore,
                    GrowthScore = entry.GrowthScore,
                    GrowthAnalysis = entry.GrowthAnalysis,
                    IsSamePerson = judgeResult.IsSamePerson,
                    IdentityMatchReason = judgeResult.IdentityMatchReason,
                    IsWoodenSpoon = false,
                    WoodenSpoonReason = null,
                    InnovationScore = entry.InnovationScore,
                    DedicationScore = entry.DedicationScore,
                    FunninessScore = entry.FunninessScore,
                    MustacheTitle = entry.MustacheTitle,
                    StyleCategory = entry.StyleCategory,
                    Roast = entry.RoastCommentary ?? string.Empty,
                    CelebrityTwin = entry.CelebrityTwin,
                    VerdictBadge = entry.VerdictBadge,
                    CreatedAt = entry.CreatedAt,
                    IsLeaderboardEligible = true,
                    IsPrizeEligible = user?.IsEligibleToWin ?? false,
                    AmountDonated = user?.AmountPaid ?? 0m,
                    IsBestEntry = isBest,
                    UserId = authenticatedUserId
                };

                return Ok(responseDto);
            }
            catch (Exception)
            {
                // If DB save fails, ensure the uploaded image is cleaned up immediately
                await _storageService.DeleteImageAsync(imageUrl);
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error judging mustache for {Name}: {Message}", request.Name, ex.Message);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    private static bool IsTransientGeminiException(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ex is TaskCanceledException or TimeoutException)
        {
            return true;
        }

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable
                                  or System.Net.HttpStatusCode.TooManyRequests
                                  or System.Net.HttpStatusCode.InternalServerError
                                  or System.Net.HttpStatusCode.BadGateway
                                  or System.Net.HttpStatusCode.GatewayTimeout
                                  or null)
            {
                // Verify it's not an explicit auth or billing error message when StatusCode is null
                var msg = httpEx.Message ?? string.Empty;
                if (msg.Contains("Invalid Gemini API credentials", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("credits are depleted", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return true;
            }
        }

        var message = ex.Message ?? string.Empty;
        return message.Contains("503", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("ServiceUnavailable", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Service Unavailable", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("overloaded", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Health check and diagnostic probe for the Movember Mustache Judge API.
    /// Returns application status, UTC timestamp, and database connectivity.
    /// </summary>
    [HttpGet("health")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHealth(CancellationToken cancellationToken = default)
    {
        bool dbConnected = false;
        try
        {
            dbConnected = await _dbContext.Database.CanConnectAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Health check database connectivity probe failed.");
        }

        return Ok(new
        {
            status = dbConnected ? "Healthy" : "Degraded",
            database = dbConnected ? "Connected" : "Disconnected",
            timestamp = DateTime.UtcNow,
            version = "2.3.0",
            service = "DVT Mustache Judge API",
            submissionsLocked = AreSubmissionsLocked()
        });
    }

    /// <summary>
    /// Upload or update the logged-in contestant's Day 1 Clean Shave baseline photo.
    /// </summary>
    [HttpPost("clean-shave")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> UploadCleanShave([FromForm] IFormFile image, CancellationToken cancellationToken = default)
    {
        if (AreSubmissionsLocked())
        {
            _logger.LogInformation("Blocked clean shave baseline upload because Movember leaderboards are locked.");
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = SubmissionsLockedMessage,
                submissionsLocked = true
            });
        }
        var authHeader = Request.Headers.Authorization.ToString();
        string? token = null;
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader.Substring("Bearer ".Length).Trim();
        }

        var payload = _tokenService.ValidateToken(token);
        if (payload == null)
        {
            return Unauthorized(new { error = "Please log in to upload your Day 1 clean shave baseline photo." });
        }

        var user = await _dbContext.Users.FindAsync(payload.UserId);
        if (user == null)
        {
            return NotFound(new { error = "User account not found." });
        }

        if (image == null || image.Length == 0)
        {
            return BadRequest(new { error = "Clean shave image is required." });
        }

        if (image.Length > 8 * 1024 * 1024)
        {
            return BadRequest(new { error = "Image file size exceeds the 8MB limit." });
        }

        var allowedExtensions = new[] { ".jpg", ".jpeg", ".png", ".webp" };
        var ext = Path.GetExtension(image.FileName).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !allowedExtensions.Contains(ext))
        {
            if (!image.ContentType.StartsWith("image/"))
            {
                return BadRequest(new { error = "Invalid image format. Allowed formats: JPEG, PNG, WebP." });
            }
        }

        using var memoryStream = new MemoryStream();
        await image.CopyToAsync(memoryStream, cancellationToken);
        var imageBytes = memoryStream.ToArray();

        // 1. Verify with Gemini AI that the contestant is genuinely clean-shaven, has a visible human face, and meets content policies
        using var verificationStream = new MemoryStream(imageBytes);
        CleanShaveVerificationResult verification;
        try
        {
            verification = await _geminiService.VerifyCleanShaveAsync(
                verificationStream,
                image.ContentType,
                user.FullName ?? user.Email,
                cancellationToken);
        }
        catch (Exception ex) when (IsTransientGeminiException(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Gemini AI unavailable (503/transient) during Day 1 clean shave verification for '{Name}'. Saving baseline attempt using fallback verification.", user.FullName ?? user.Email);
            verification = GeminiJudgeService.GenerateFallbackCleanShaveResult(user.FullName ?? user.Email);
        }

        if (!verification.IsAppropriate)
        {
            return BadRequest(new
            {
                error = !string.IsNullOrWhiteSpace(verification.InappropriateReason)
                    ? $"Photo rejected: {verification.InappropriateReason}"
                    : "Photo rejected due to content policy violation."
            });
        }

        if (!verification.HasFace)
        {
            return BadRequest(new
            {
                error = !string.IsNullOrWhiteSpace(verification.Feedback)
                    ? verification.Feedback
                    : "No human face detected! Please snap a clear selfie centering your face."
            });
        }

        if (!verification.IsCleanShaven)
        {
            return BadRequest(new
            {
                error = !string.IsNullOrWhiteSpace(verification.Feedback)
                    ? verification.Feedback
                    : "You must be clean-shaven to establish your Day 1 baseline. Please shave and snap a fresh photo!"
            });
        }

        // 2. Verified clean-shaven: upload to storage and link to user
        using var uploadStream = new MemoryStream(imageBytes);
        var uploadResult = await _storageService.UploadImageAsync(
            uploadStream,
            image.FileName,
            image.ContentType);

        user.CleanShaveImageUrl = uploadResult.ImageUrl;
        user.CleanShaveUploadedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            cleanShaveImageUrl = user.CleanShaveImageUrl,
            cleanShaveUploadedAt = user.CleanShaveUploadedAt,
            message = !string.IsNullOrWhiteSpace(verification.Feedback)
                ? verification.Feedback
                : "Day 1 Clean Shave baseline verified and saved successfully!"
        });
    }

    /// <summary>
    /// Retrieve the live leaderboard.
    /// Only top-scoring entry per contestant is displayed.
    /// Open to all contestants. Donated contestants (R100+) are marked as prize-eligible.
    /// </summary>
    [HttpGet("leaderboard")]
    [ProducesResponseType(typeof(LeaderboardResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLeaderboard(
        [FromQuery] int limit = 50,
        [FromQuery] string? category = null,
        [FromQuery] string division = "mustache")
    {
        if (limit <= 0) limit = 50;
        if (limit > 200) limit = 200;

        var isAllDivisions = string.Equals(division, "all", StringComparison.OrdinalIgnoreCase);
        var isCreative = string.Equals(division, "creative", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(division, "creativemustache", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(division, "crazyhair", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(division, "hair", StringComparison.OrdinalIgnoreCase);

        List<MustacheEntry>? allVisible = null;
        decimal totalFundsRaisedZar = 0m;

        lock (_leaderboardCacheLock)
        {
            if (_cachedVisibleEntries != null && DateTime.UtcNow < _leaderboardCacheExpiresAtUtc)
            {
                allVisible = _cachedVisibleEntries;
                totalFundsRaisedZar = _cachedTotalFundsRaisedZar;
            }
        }

        if (allVisible == null)
        {
            allVisible = await _dbContext.MustacheEntries
                .Include(e => e.User)
                .AsNoTracking()
                .Where(e => !e.IsHidden)
                .ToListAsync();

            try
            {
                var participantDonations = await _dbContext.Users
                    .Where(u => u.Role != "Admin"
                             && u.Email.ToLower() != "admin@dvt.co.za"
                             && u.FullName.ToLower() != "movember admin"
                             && !u.FullName.ToLower().Contains("alex movember")
                             && u.Email.ToLower() != "testparticipant@gmail.com")
                    .SumAsync(u => u.AmountPaid ?? 0m);
                var externalDonations = await _dbContext.ExternalDonations
                    .SumAsync(d => (decimal?)d.Amount) ?? 0m;
                totalFundsRaisedZar = participantDonations + externalDonations;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not calculate totalFundsRaisedZar for leaderboard.");
            }

            lock (_leaderboardCacheLock)
            {
                _cachedVisibleEntries = allVisible;
                _cachedTotalFundsRaisedZar = totalFundsRaisedZar;
                _leaderboardCacheExpiresAtUtc = DateTime.UtcNow.AddSeconds(10);
            }
        }

        // Calculate competition division counts (deduplicated by contestant: top scoring entry per contestant)
        var mustacheCount = allVisible
            .Where(e => !IsCreativeEntry(e))
            .GroupBy(e => e.UserId.HasValue ? e.UserId.Value.ToString() : e.Id.ToString())
            .Count();

        var creativeCount = allVisible
            .Where(e => IsCreativeEntry(e))
            .GroupBy(e => e.UserId.HasValue ? e.UserId.Value.ToString() : e.Id.ToString())
            .Count();

        var divisionEntries = isAllDivisions
            ? allVisible.ToList()
            : isCreative
                ? allVisible.Where(e => IsCreativeEntry(e)).ToList()
                : allVisible.Where(e => !IsCreativeEntry(e)).ToList();

        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            divisionEntries = divisionEntries
                .Where(e => string.Equals(e.StyleCategory, category, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Deduplicate per contestant: single best score entry per contestant!
        var topPerContestant = divisionEntries
            .GroupBy(e => e.UserId.HasValue ? e.UserId.Value.ToString() : e.Id.ToString())
            .Select(g => g.OrderByDescending(e => e.OverallScore).ThenByDescending(e => e.CreatedAt).First())
            .OrderByDescending(e => e.OverallScore)
            .ThenByDescending(e => e.CreatedAt)
            .ToList();

        var totalEntries = topPerContestant.Count;

        var entries = topPerContestant
            .Take(limit)
            .Select((e, idx) => new LeaderboardEntryDto
            {
                Rank = idx + 1,
                Id = e.Id,
                ContestantName = e.ContestantName,
                ImageUrl = e.ImageUrl,
                ThumbnailUrl = e.ThumbnailUrl,
                CleanShaveImageUrl = e.CleanShaveImageUrl,
                CompetitionType = e.CompetitionType,
                IsPrizeEligible = e.User != null && (e.User.LeaderboardPaid || e.User.AmountPaid >= 100),
                AmountDonated = e.User?.AmountPaid ?? 0m,
                OverallScore = e.OverallScore,
                DensityScore = e.DensityScore,
                SymmetryScore = e.SymmetryScore,
                SwaggerScore = e.SwaggerScore,
                GrowthScore = e.GrowthScore,
                GrowthAnalysis = e.GrowthAnalysis,
                IsWoodenSpoon = false,
                WoodenSpoonReason = null,
                InnovationScore = e.InnovationScore,
                DedicationScore = e.DedicationScore,
                FunninessScore = e.FunninessScore,
                MustacheTitle = e.MustacheTitle,
                StyleCategory = e.StyleCategory,
                Roast = e.RoastCommentary,
                CelebrityTwin = e.CelebrityTwin,
                VerdictBadge = e.VerdictBadge,
                CreatedAt = e.CreatedAt
            })
            .ToList();

        return Ok(new LeaderboardResponseDto
        {
            TotalEntries = totalEntries,
            MustacheEntriesCount = mustacheCount,
            CreativeMustacheEntriesCount = creativeCount,
            CrazyHairEntriesCount = creativeCount,
            ChampionshipEntriesCount = mustacheCount,
            WoodenSpoonEntriesCount = 0,
            TotalFundsRaisedZar = totalFundsRaisedZar,
            Division = isCreative ? "creative" : "mustache",
            SubmissionsLocked = AreSubmissionsLocked(),
            Entries = entries
        });
    }

    /// <summary>
    /// Retrieve all submissions for the logged in user's dashboard vault.
    /// </summary>
    [HttpGet("my-entries")]
    [ProducesResponseType(typeof(UserEntriesResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMyEntries()
    {
        var authHeader = Request.Headers.Authorization.ToString();
        string? token = null;
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader.Substring("Bearer ".Length).Trim();
        }

        var payload = _tokenService.ValidateToken(token);
        if (payload == null)
        {
            return Unauthorized(new { error = "Please log in to access your personal dashboard vault." });
        }

        var user = await _dbContext.Users.FindAsync(payload.UserId);
        if (user == null)
        {
            return NotFound(new { error = "User account not found." });
        }

        var userEntries = await _dbContext.MustacheEntries
            .AsNoTracking()
            .Where(e => e.UserId == user.Id && !e.IsHidden)
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync();

        var bestEntry = userEntries.OrderByDescending(e => e.OverallScore).ThenByDescending(e => e.CreatedAt).FirstOrDefault();

        // Calculate user's rank on the live competition leaderboard
        int? rank = null;
        if (bestEntry != null)
        {
            bool isBestCreative = IsCreativeEntry(bestEntry);
            var allDivisionEntries = await _dbContext.MustacheEntries
                .Include(e => e.User)
                .AsNoTracking()
                .Where(e => !e.IsHidden)
                .ToListAsync();

            var topPerUser = allDivisionEntries
                .Where(e => IsCreativeEntry(e) == isBestCreative)
                .GroupBy(e => e.UserId.HasValue ? e.UserId.Value.ToString() : e.Id.ToString())
                .Select(g => g.OrderByDescending(x => x.OverallScore).ThenByDescending(x => x.CreatedAt).First())
                .OrderByDescending(x => x.OverallScore)
                .ThenByDescending(x => x.CreatedAt)
                .ToList();

            var userIndex = topPerUser.FindIndex(e => e.UserId == user.Id);
            if (userIndex >= 0)
            {
                rank = userIndex + 1;
            }
        }

        var entryDtos = userEntries.Select(e => new UserEntryDto
        {
            Id = e.Id,
            ContestantName = e.ContestantName,
            ImageUrl = e.ImageUrl,
            ThumbnailUrl = e.ThumbnailUrl,
            CleanShaveImageUrl = e.CleanShaveImageUrl,
            CompetitionType = e.CompetitionType,
            IsPrizeEligible = user.IsEligibleToWin,
            AmountDonated = user.AmountPaid ?? 0m,
            OverallScore = e.OverallScore,
            DensityScore = e.DensityScore,
            SymmetryScore = e.SymmetryScore,
            SwaggerScore = e.SwaggerScore,
            GrowthScore = e.GrowthScore,
            GrowthAnalysis = e.GrowthAnalysis,
            IsWoodenSpoon = false,
            WoodenSpoonReason = null,
            InnovationScore = e.InnovationScore,
            DedicationScore = e.DedicationScore,
            FunninessScore = e.FunninessScore,
            MustacheTitle = e.MustacheTitle,
            StyleCategory = e.StyleCategory,
            Roast = e.RoastCommentary,
            CelebrityTwin = e.CelebrityTwin,
            VerdictBadge = e.VerdictBadge,
            CreatedAt = e.CreatedAt,
            IsBestEntry = bestEntry != null && e.Id == bestEntry.Id
        }).ToList();

        return Ok(new UserEntriesResponseDto
        {
            UserId = user.Id,
            FullName = user.FullName,
            Email = user.Email,
            LeaderboardPaid = user.LeaderboardPaid,
            QuizPaid = user.QuizPaid,
            IsPrizeEligible = user.IsEligibleToWin,
            AmountDonated = user.AmountPaid ?? 0m,
            PreferredCompetition = user.PreferredCompetition ?? "Mustache",
            CleanShaveImageUrl = user.CleanShaveImageUrl,
            CleanShaveUploadedAt = user.CleanShaveUploadedAt,
            TotalSubmissions = userEntries.Count,
            BestScore = bestEntry?.OverallScore ?? 0,
            LeaderboardRank = rank,
            SubmissionsLocked = AreSubmissionsLocked(),
            Entries = entryDtos
        });
    }

    /// <summary>
    /// Retrieve a single mustache entry by its unique ID.
    /// </summary>
    [HttpGet("entry/{id:guid}")]
    [ProducesResponseType(typeof(JudgeResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetEntryById(Guid id)
    {
        var entry = await _dbContext.MustacheEntries
            .Include(e => e.User)
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == id && !e.IsHidden);

        if (entry == null)
        {
            return NotFound(new { error = "Mustache entry not found." });
        }

        return Ok(new JudgeResponseDto
        {
            Id = entry.Id,
            ContestantName = entry.ContestantName,
            ImageUrl = entry.ImageUrl,
            ThumbnailUrl = entry.ThumbnailUrl,
            CleanShaveImageUrl = entry.CleanShaveImageUrl,
            CompetitionType = entry.CompetitionType,
            IsPrizeEligible = entry.User != null && (entry.User.LeaderboardPaid || entry.User.AmountPaid >= 100),
            AmountDonated = entry.User?.AmountPaid ?? 0m,
            OverallScore = entry.OverallScore,
            DensityScore = entry.DensityScore,
            SymmetryScore = entry.SymmetryScore,
            SwaggerScore = entry.SwaggerScore,
            GrowthScore = entry.GrowthScore,
            GrowthAnalysis = entry.GrowthAnalysis,
            IsWoodenSpoon = false,
            WoodenSpoonReason = null,
            InnovationScore = entry.InnovationScore,
            DedicationScore = entry.DedicationScore,
            FunninessScore = entry.FunninessScore,
            MustacheTitle = entry.MustacheTitle,
            StyleCategory = entry.StyleCategory,
            Roast = entry.RoastCommentary,
            CelebrityTwin = entry.CelebrityTwin,
            VerdictBadge = entry.VerdictBadge,
            CreatedAt = entry.CreatedAt
        });
    }

    // ==========================================
    // ADMIN PORTAL ENDPOINTS
    // ==========================================

    private bool IsAdminAuthorized()
    {
        var configuredPassword = Environment.GetEnvironmentVariable("ADMIN_PASSWORD")
                                 ?? _configuration["Admin:Password"];

        if (Request.Headers.TryGetValue("X-Admin-Password", out var headerPassword) &&
            !string.IsNullOrEmpty(configuredPassword) &&
            headerPassword == configuredPassword)
        {
            return true;
        }

        if (Request.Query.TryGetValue("password", out var queryPassword) &&
            !string.IsNullOrEmpty(configuredPassword) &&
            queryPassword == configuredPassword)
        {
            return true;
        }

        var authHeader = Request.Headers.Authorization.ToString();
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader.Substring("Bearer ".Length).Trim();
            var payload = _tokenService.ValidateToken(token);
            if (payload != null && payload.Role == "Admin")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Authenticate admin with password from env / config.
    /// </summary>
    [HttpPost("admin/login")]
    public IActionResult AdminLogin([FromBody] AdminLoginRequest request)
    {
        var configuredPassword = Environment.GetEnvironmentVariable("ADMIN_PASSWORD")
                                 ?? _configuration["Admin:Password"];

        if (!string.IsNullOrEmpty(configuredPassword) && string.Equals(request.Password, configuredPassword))
        {
            return Ok(new { success = true, token = configuredPassword });
        }

        return Unauthorized(new { error = "Invalid admin password." });
    }

    /// <summary>
    /// List all entries (including hidden ones) with moderation controls.
    /// </summary>
    [HttpGet("admin/entries")]
    public async Task<IActionResult> GetAdminEntries()
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var allEntries = await _dbContext.MustacheEntries
            .Include(e => e.User)
            .AsNoTracking()
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync();

        var total = allEntries.Count;
        var visible = allEntries.Count(e => !e.IsHidden);
        var hidden = allEntries.Count(e => e.IsHidden);
        var mustacheCount = allEntries.Count(e => !IsCreativeEntry(e));
        var creativeCount = allEntries.Count(e => IsCreativeEntry(e));
        var championship = mustacheCount;
        var prizeEligible = allEntries.Count(e => e.User != null && (e.User.LeaderboardPaid || (e.User.AmountPaid.HasValue && e.User.AmountPaid.Value >= 100)));
        var participantDonationsSum = await _dbContext.Users
            .Where(u => u.Role != "Admin"
                     && u.Email.ToLower() != "admin@dvt.co.za"
                     && u.FullName.ToLower() != "movember admin"
                     && !u.FullName.ToLower().Contains("alex movember")
                     && u.Email.ToLower() != "testparticipant@gmail.com")
            .SumAsync(u => u.AmountPaid ?? 0m);
        var externalDonationsSum = await _dbContext.ExternalDonations.SumAsync(d => (decimal?)d.Amount) ?? 0m;
        var totalDonations = participantDonationsSum + externalDonationsSum;
        var avg = total > 0 ? Math.Round(allEntries.Average(e => e.OverallScore), 1) : 0;
        var top = total > 0 ? allEntries.Max(e => e.OverallScore) : 0;

        var entryDtos = allEntries.Select((e, idx) => new AdminEntryDto
        {
            Rank = idx + 1,
            Id = e.Id,
            ContestantName = e.ContestantName,
            ImageUrl = e.ImageUrl,
            ThumbnailUrl = e.ThumbnailUrl,
            CleanShaveImageUrl = e.CleanShaveImageUrl,
            CompetitionType = e.CompetitionType,
            IsPrizeEligible = e.User != null && (e.User.LeaderboardPaid || (e.User.AmountPaid.HasValue && e.User.AmountPaid.Value >= 100)),
            AmountDonated = e.User?.AmountPaid ?? 0m,
            OverallScore = e.OverallScore,
            DensityScore = e.DensityScore,
            SymmetryScore = e.SymmetryScore,
            SwaggerScore = e.SwaggerScore,
            GrowthScore = e.GrowthScore,
            GrowthAnalysis = e.GrowthAnalysis,
            IsWoodenSpoon = false,
            WoodenSpoonReason = null,
            InnovationScore = e.InnovationScore,
            DedicationScore = e.DedicationScore,
            FunninessScore = e.FunninessScore,
            MustacheTitle = e.MustacheTitle,
            StyleCategory = e.StyleCategory,
            Roast = e.RoastCommentary,
            CelebrityTwin = e.CelebrityTwin,
            VerdictBadge = e.VerdictBadge,
            CreatedAt = e.CreatedAt,
            IsHidden = e.IsHidden
        }).ToList();

        return Ok(new AdminOverviewDto
        {
            TotalSubmissions = total,
            VisibleCount = visible,
            HiddenCount = hidden,
            MustacheCount = mustacheCount,
            CreativeMustacheCount = creativeCount,
            CrazyHairCount = creativeCount,
            ChampionshipCount = championship,
            WoodenSpoonCount = 0,
            PrizeEligibleCount = prizeEligible,
            TotalDonations = totalDonations,
            AverageScore = avg,
            TopScore = top,
            RemainingAiQuota = _rateLimiter.GetRemainingRequests(),
            MaxAiQuotaPerMinute = _rateLimiter.MaxRequestsPerMinute,
            SecondsUntilQuotaReset = (int)Math.Ceiling(_rateLimiter.GetTimeUntilNextWindow().TotalSeconds),
            QueuedRequestsCount = _rateLimiter.QueuedRequestsCount,
            Entries = entryDtos
        });
    }

    /// <summary>
    /// List all registered contestants and their donation / prize eligibility statuses for the admin panel.
    /// </summary>
    [HttpGet("admin/contestants")]
    public async Task<IActionResult> GetAdminContestants()
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var users = await _dbContext.Users
            .Where(u => u.Role != "Admin" 
                     && u.Email.ToLower() != "admin@dvt.co.za" 
                     && u.FullName.ToLower() != "movember admin" 
                     && !u.FullName.ToLower().Contains("alex movember")
                     && u.Email.ToLower() != "testparticipant@gmail.com")
            .Include(u => u.Entries.Where(e => !e.IsHidden))
            .AsNoTracking()
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync();

        var contestantDtos = users.Select(u =>
        {
            var best = u.Entries.OrderByDescending(e => e.OverallScore).FirstOrDefault();
            return new ContestantSummaryDto(
                u.Id,
                u.Email,
                u.FullName,
                u.Role,
                u.LeaderboardPaid,
                u.QuizPaid,
                u.Entries.Count,
                best?.OverallScore ?? 0,
                best?.MustacheTitle,
                best?.ThumbnailUrl,
                u.CreatedAt,
                u.CleanShaveImageUrl,
                u.CleanShaveUploadedAt,
                u.PaymentMethod,
                u.PreferredCompetition ?? "Mustache",
                u.AmountPaid
            );
        }).ToList();

        var prizeEligibleCount = users.Count(u => u.IsEligibleToWin);
        var participantDonations = users.Sum(u => u.AmountPaid ?? 0m);

        var externalDonationsList = await _dbContext.ExternalDonations
            .AsNoTracking()
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync();
        var externalDonationsTotal = externalDonationsList.Sum(d => d.Amount);
        var totalDonations = participantDonations + externalDonationsTotal;

        var mustacheContestants = users.Count(u => u.PreferredCompetition != "CreativeMustache" && u.PreferredCompetition != "CrazyHair");
        var creativeContestants = users.Count(u => u.PreferredCompetition == "CreativeMustache" || u.PreferredCompetition == "CrazyHair");

        return Ok(new
        {
            totalContestants = users.Count,
            leaderboardPaidCount = prizeEligibleCount,
            quizPaidCount = 0,
            eligibleContestantsCount = prizeEligibleCount,
            mustacheContestantsCount = mustacheContestants,
            creativeMustacheContestantsCount = creativeContestants,
            crazyHairContestantsCount = creativeContestants,
            participantFundsRaisedZar = participantDonations,
            externalFundsRaisedZar = externalDonationsTotal,
            totalFundsRaisedZar = totalDonations,
            totalDonationsZar = totalDonations,
            externalDonations = externalDonationsList,
            contestants = contestantDtos
        });
    }

    /// <summary>
    /// Set a contestant's custom donation amount and automatic grand prize eligibility (R100+).
    /// </summary>
    [HttpPost("admin/contestant/{id:guid}/set-donation")]
    public async Task<IActionResult> SetContestantDonation(Guid id, [FromBody] SetDonationRequest request)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var user = await _dbContext.Users.FindAsync(id);
        if (user == null)
        {
            return NotFound(new { error = "Contestant not found." });
        }

        decimal newAmount;
        if (request.Amount.HasValue)
        {
            newAmount = Math.Max(0m, Math.Round(request.Amount.Value, 2));
        }
        else if (request.Eligible == true)
        {
            newAmount = Math.Max(100m, user.AmountPaid ?? 0m);
        }
        else
        {
            newAmount = 0m;
        }

        user.AmountPaid = newAmount;
        user.LeaderboardPaid = newAmount >= 100m;

        if (newAmount > 0m)
        {
            if (string.IsNullOrEmpty(user.PaymentMethod))
            {
                user.PaymentMethod = "DonationConfirmed";
            }
            user.PaidAt ??= DateTime.UtcNow;
        }
        else
        {
            user.PaidAt = null;
        }

        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        var statusLabel = user.IsEligibleToWin
            ? "Grand Prize Eligible (R100+)"
            : (user.AmountPaid > 0 ? "Community Supporter (< R100)" : "No Donation Recorded");

        return Ok(new
        {
            userId = user.Id,
            fullName = user.FullName,
            leaderboardPaid = user.LeaderboardPaid,
            amountPaid = user.AmountPaid,
            isEligibleToWin = user.IsEligibleToWin,
            message = $"Updated {user.FullName}'s donation to R{user.AmountPaid:0.##} ({statusLabel})."
        });
    }

    /// <summary>
    /// Add a non-participant / company / sponsor donation to the total funds raised.
    /// </summary>
    [HttpPost("admin/external-donations")]
    public async Task<IActionResult> AddExternalDonation([FromBody] AddExternalDonationRequest request)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        if (string.IsNullOrWhiteSpace(request.DonorName))
        {
            return BadRequest(new { error = "Donor or source name is required." });
        }

        if (request.Amount <= 0)
        {
            return BadRequest(new { error = "Donation amount must be greater than R0." });
        }

        var donation = new ExternalDonation
        {
            Id = Guid.NewGuid(),
            DonorName = request.DonorName.Trim(),
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            Amount = Math.Round(request.Amount, 2),
            CreatedAt = DateTime.UtcNow
        };

        _dbContext.ExternalDonations.Add(donation);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new
        {
            donation,
            message = $"Added R{donation.Amount:0.##} contribution from {donation.DonorName}."
        });
    }

    /// <summary>
    /// Delete a non-participant / company donation entry.
    /// </summary>
    [HttpDelete("admin/external-donations/{id:guid}")]
    public async Task<IActionResult> DeleteExternalDonation(Guid id)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var donation = await _dbContext.ExternalDonations.FindAsync(id);
        if (donation == null)
        {
            return NotFound(new { error = "External donation entry not found." });
        }

        _dbContext.ExternalDonations.Remove(donation);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new
        {
            id = donation.Id,
            message = $"Removed R{donation.Amount:0.##} contribution from {donation.DonorName}."
        });
    }

    /// <summary>
    /// Permanently delete a contestant account and all associated submissions/quiz scores.
    /// </summary>
    [HttpDelete("admin/contestant/{id:guid}")]
    public async Task<IActionResult> DeleteContestantAccount(Guid id)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var user = await _dbContext.Users
            .Include(u => u.Entries)
            .FirstOrDefaultAsync(u => u.Id == id);

        if (user == null)
        {
            return NotFound(new { error = "Contestant not found." });
        }

        if (user.Role == "Admin")
        {
            return BadRequest(new { error = "Admin accounts cannot be deleted." });
        }

        // Delete associated entry photos from storage if available
        foreach (var entry in user.Entries)
        {
            try
            {
                await _storageService.DeleteImageAsync(entry.ImageUrl);
                if (!string.IsNullOrWhiteSpace(entry.ThumbnailUrl))
                {
                    await _storageService.DeleteImageAsync(entry.ThumbnailUrl);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete storage image for entry {EntryId}", entry.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(user.CleanShaveImageUrl))
        {
            try
            {
                await _storageService.DeleteImageAsync(user.CleanShaveImageUrl);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete clean shave image for user {UserId}", user.Id);
            }
        }

        _dbContext.MustacheEntries.RemoveRange(user.Entries);
        _dbContext.Users.Remove(user);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        _logger.LogInformation("Admin permanently deleted contestant account {UserId} ({Email}).", user.Id, user.Email);

        return Ok(new
        {
            success = true,
            message = $"Contestant {user.FullName} ({user.Email}) and all their entries have been permanently deleted."
        });
    }

    /// <summary>
    /// Toggle or set a contestant's R100 Leaderboard fee payment status.
    /// </summary>
    [HttpPost("admin/contestant/{id:guid}/toggle-leaderboard-paid")]
    public async Task<IActionResult> ToggleLeaderboardPaid(Guid id, [FromBody] TogglePaymentRequest? req = null)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var user = await _dbContext.Users.FindAsync(id);
        if (user == null)
        {
            return NotFound(new { error = "Contestant not found." });
        }

        user.LeaderboardPaid = req != null ? req.Paid : !user.LeaderboardPaid;
        if (user.LeaderboardPaid && string.IsNullOrEmpty(user.PaymentMethod))
        {
            user.PaymentMethod = "ManualAdmin";
            user.PaidAt = DateTime.UtcNow;
        }

        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new
        {
            userId = user.Id,
            fullName = user.FullName,
            leaderboardPaid = user.LeaderboardPaid,
            paymentMethod = user.PaymentMethod,
            message = user.LeaderboardPaid
                ? $"{user.FullName}'s R100 Leaderboard fee approved! Their top mustache is now live on the public leaderboard."
                : $"{user.FullName}'s Leaderboard status set to unpaid."
        });
    }

    /// <summary>
    /// Toggle or set a contestant's R50 Quiz Arena fee payment status.
    /// </summary>
    [HttpPost("admin/contestant/{id:guid}/toggle-quiz-paid")]
    public async Task<IActionResult> ToggleQuizPaid(Guid id, [FromBody] TogglePaymentRequest? req = null)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var user = await _dbContext.Users.FindAsync(id);
        if (user == null)
        {
            return NotFound(new { error = "Contestant not found." });
        }

        user.QuizPaid = req != null ? req.Paid : !user.QuizPaid;
        if (user.QuizPaid && string.IsNullOrEmpty(user.PaymentMethod))
        {
            user.PaymentMethod = "ManualAdmin";
            user.PaidAt = DateTime.UtcNow;
        }

        await _dbContext.SaveChangesAsync();

        return Ok(new
        {
            userId = user.Id,
            fullName = user.FullName,
            quizPaid = user.QuizPaid,
            paymentMethod = user.PaymentMethod,
            message = user.QuizPaid
                ? $"{user.FullName}'s R50 Quiz pass approved! They can now enter the Quiz Arena."
                : $"{user.FullName}'s Quiz pass set to unpaid."
        });
    }

    /// <summary>
    /// Toggle visibility of a contestant's entry on the public leaderboard.
    /// </summary>
    [HttpPost("admin/entry/{id:guid}/toggle-hide")]
    public async Task<IActionResult> ToggleHideEntry(Guid id)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var entry = await _dbContext.MustacheEntries.FindAsync(id);
        if (entry == null)
        {
            return NotFound(new { error = "Entry not found." });
        }

        entry.IsHidden = !entry.IsHidden;
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new { id = entry.Id, isHidden = entry.IsHidden });
    }

    /// <summary>
    /// Toggle whether an entry belongs to the Mustache Challenge or Creative Mustache Challenge.
    /// </summary>
    [HttpPost("admin/entry/{id:guid}/toggle-track")]
    [HttpPost("admin/entry/{id:guid}/toggle-woodenspoon")]
    public async Task<IActionResult> ToggleChallengeTrack(Guid id)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var entry = await _dbContext.MustacheEntries
            .Include(e => e.User)
            .FirstOrDefaultAsync(e => e.Id == id);
        if (entry == null)
        {
            return NotFound(new { error = "Entry not found." });
        }

        bool wasCreative = IsCreativeEntry(entry);
        entry.CompetitionType = wasCreative ? "Mustache" : "CreativeMustache";
        entry.IsWoodenSpoon = false;
        entry.WoodenSpoonReason = null;
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new { id = entry.Id, isWoodenSpoon = false, competitionType = entry.CompetitionType, woodenSpoonReason = (string?)null });
    }

    /// <summary>
    /// Permanently delete an entry owned by the authenticated participant.
    /// </summary>
    [HttpDelete("my-entry/{id:guid}")]
    public async Task<IActionResult> DeleteMyEntry(Guid id)
    {
        var authHeader = Request.Headers.Authorization.ToString();
        string? token = null;
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader.Substring("Bearer ".Length).Trim();
        }

        var payload = _tokenService.ValidateToken(token);
        if (payload == null)
        {
            return Unauthorized(new { error = "Please log in to delete your submission." });
        }

        var entry = await _dbContext.MustacheEntries.FindAsync(id);
        if (entry == null)
        {
            return NotFound(new { error = "Submission not found." });
        }

        // Only the owner of the entry (or an admin) can delete it
        if (entry.UserId != payload.UserId && !string.Equals(payload.Role, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "You are not authorized to delete another contestant's submission." });
        }

        if (!string.IsNullOrWhiteSpace(entry.ImageUrl))
        {
            try
            {
                await _storageService.DeleteImageAsync(entry.ImageUrl);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete storage image for {Id}", entry.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.ThumbnailUrl) && entry.ThumbnailUrl != entry.ImageUrl)
        {
            try
            {
                await _storageService.DeleteImageAsync(entry.ThumbnailUrl);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete thumbnail storage image for {Id}", entry.Id);
            }
        }

        _dbContext.MustacheEntries.Remove(entry);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        _logger.LogInformation("Participant {UserId} permanently deleted submission {EntryId}.", payload.UserId, id);

        return Ok(new
        {
            success = true,
            message = "Submission deleted permanently.",
            deletedEntryId = id
        });
    }

    /// <summary>
    /// Permanently delete an entry.
    /// </summary>
    [HttpDelete("admin/entry/{id:guid}")]
    public async Task<IActionResult> DeleteEntry(Guid id)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var entry = await _dbContext.MustacheEntries.FindAsync(id);
        if (entry == null)
        {
            return NotFound(new { error = "Entry not found." });
        }

        if (!string.IsNullOrWhiteSpace(entry.ImageUrl))
        {
            try
            {
                await _storageService.DeleteImageAsync(entry.ImageUrl);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete storage image for {Id}", entry.Id);
            }
        }

        _dbContext.MustacheEntries.Remove(entry);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new { success = true, message = "Entry deleted permanently." });
    }

    /// <summary>
    /// Permanently delete multiple selected entries.
    /// </summary>
    [HttpPost("admin/entries/bulk-delete")]
    public async Task<IActionResult> BulkDeleteEntries([FromBody] BulkDeleteRequestDto request)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        if (request?.Ids == null || request.Ids.Count == 0)
        {
            return BadRequest(new { error = "No entry IDs provided for deletion." });
        }

        var entries = await _dbContext.MustacheEntries
            .Where(e => request.Ids.Contains(e.Id))
            .ToListAsync();

        if (entries.Count == 0)
        {
            return Ok(new { success = true, deletedCount = 0, message = "No matching entries found." });
        }

        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.ImageUrl))
            {
                try
                {
                    await _storageService.DeleteImageAsync(entry.ImageUrl);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete storage image {Url} for entry {Id}", entry.ImageUrl, entry.Id);
                }
            }
        }

        _dbContext.MustacheEntries.RemoveRange(entries);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new { success = true, deletedCount = entries.Count, message = $"Successfully deleted {entries.Count} selected entries." });
    }

    /// <summary>
    /// Permanently delete all entries and clean up storage images.
    /// </summary>
    [HttpPost("admin/entries/delete-all")]
    public async Task<IActionResult> DeleteAllEntries()
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        var allEntries = await _dbContext.MustacheEntries.ToListAsync();
        var count = allEntries.Count;

        if (count == 0)
        {
            return Ok(new { success = true, deletedCount = 0, message = "Database is already empty." });
        }

        foreach (var entry in allEntries)
        {
            if (!string.IsNullOrWhiteSpace(entry.ImageUrl))
            {
                try
                {
                    await _storageService.DeleteImageAsync(entry.ImageUrl);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete storage image {Url} for entry {Id}", entry.ImageUrl, entry.Id);
                }
            }
        }

        _dbContext.MustacheEntries.RemoveRange(allEntries);
        await _dbContext.SaveChangesAsync();
        InvalidateLeaderboardCache();

        return Ok(new { success = true, deletedCount = count, message = $"All {count} entries have been permanently deleted." });
    }

    /// <summary>
    /// Helper to download remote Cloudinary images or read local disk image bytes.
    /// </summary>
    private async Task<(byte[]? bytes, string contentType)> LoadImageBytesAsync(string imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return (null, "image/jpeg");

        var webRoot = _environment.WebRootPath;
        if (string.IsNullOrWhiteSpace(webRoot))
        {
            webRoot = Path.Combine(_environment.ContentRootPath, "wwwroot");
        }

        // 1. First check if the file exists locally on disk (handles local storage, test runs, and localhost URLs)
        try
        {
            string fileName;
            if (Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri))
            {
                fileName = Path.GetFileName(uri.LocalPath);
            }
            else
            {
                fileName = Path.GetFileName(imageUrl.TrimStart('/'));
            }

            if (!string.IsNullOrWhiteSpace(fileName))
            {
                // Check in both wwwroot/uploads/ and wwwroot/
                var inUploadsPath = Path.Combine(webRoot, "uploads", fileName);
                var directPath = Path.Combine(webRoot, fileName);

                var targetPath = System.IO.File.Exists(inUploadsPath) ? inUploadsPath
                               : (System.IO.File.Exists(directPath) ? directPath : null);

                if (targetPath != null)
                {
                    var bytes = await System.IO.File.ReadAllBytesAsync(targetPath);
                    var ext = Path.GetExtension(targetPath).ToLowerInvariant();
                    var ct = ext switch
                    {
                        ".png" => "image/png",
                        ".webp" => "image/webp",
                        _ => "image/jpeg"
                    };
                    return (bytes, ct);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed local filesystem check for {Url}", imageUrl);
        }

        // 2. Download from remote storage (e.g. Cloudinary CDN)
        if (imageUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            imageUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var client = new HttpClient();
                client.Timeout = TimeSpan.FromSeconds(25);
                var resp = await client.GetAsync(imageUrl);
                if (resp.IsSuccessStatusCode)
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    var ct = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                    return (bytes, ct);
                }
                else
                {
                    _logger.LogWarning("Remote image download returned status {Status} for {Url}", resp.StatusCode, imageUrl);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to download image from {Url}", imageUrl);
            }
        }

        return (null, "image/jpeg");
    }

    /// <summary>
    /// Re-analyse selected entries using the Gemini AI judge, strictly respecting rate limits.
    /// </summary>
    [HttpPost("admin/entries/reanalyse")]
    public async Task<IActionResult> ReanalyseEntries([FromBody] ReanalyseRequestDto request, CancellationToken cancellationToken = default)
    {
        if (!IsAdminAuthorized())
        {
            return Unauthorized(new { error = "Admin authorization required." });
        }

        if (request?.Ids == null || request.Ids.Count == 0)
        {
            return BadRequest(new { error = "No entry IDs specified for re-analysis." });
        }

        var entries = await _dbContext.MustacheEntries
            .Include(e => e.User)
            .Where(e => request.Ids.Contains(e.Id))
            .ToListAsync(cancellationToken);

        if (entries.Count == 0)
        {
            return NotFound(new { error = "None of the specified entries were found." });
        }

        var updatedEntries = new List<AdminEntryDto>();
        int reanalysedCount = 0;
        int rateLimitedCount = 0;
        string? rateLimitReason = null;

        foreach (var entry in entries)
        {
            // For bulk re-analysis of multiple entries, if quota is depleted, defer remainder
            // to avoid long HTTP blocking. Single-entry requests queue naturally.
            if (entries.Count > 1 && _rateLimiter.GetRemainingRequests() <= 0)
            {
                var waitTime = _rateLimiter.GetTimeUntilNextWindow();
                rateLimitedCount = entries.Count - reanalysedCount;
                rateLimitReason = $"Rate limit reached (max {_rateLimiter.MaxRequestsPerMinute} evaluations per minute). {reanalysedCount} re-analysed, {rateLimitedCount} deferred. Please wait {Math.Ceiling(waitTime.TotalSeconds)}s.";
                _logger.LogWarning("Bulk re-analysis stopped for remaining {Count} entries: {Reason}", rateLimitedCount, rateLimitReason);
                break;
            }

            var (imageBytes, contentType) = await LoadImageBytesAsync(entry.ImageUrl);
            if (imageBytes == null || imageBytes.Length == 0)
            {
                _logger.LogWarning("Cannot re-analyse entry {Id} ({Name}): image could not be loaded from {Url}", 
                    entry.Id, entry.ContestantName, entry.ImageUrl);
                continue;
            }

            bool isCreative = IsCreativeEntry(entry);
            string entryTrack = isCreative ? "CreativeMustache" : "Mustache";
            entry.CompetitionType = entryTrack;

            byte[]? cleanShaveBytes = null;
            string? cleanShaveMime = null;
            var cleanShaveUrl = !string.IsNullOrWhiteSpace(entry.CleanShaveImageUrl)
                ? entry.CleanShaveImageUrl
                : entry.User?.CleanShaveImageUrl;

            if (!isCreative && !string.IsNullOrWhiteSpace(cleanShaveUrl))
            {
                var loadedBaseline = await LoadImageBytesAsync(cleanShaveUrl);
                cleanShaveBytes = loadedBaseline.bytes;
                cleanShaveMime = loadedBaseline.contentType;
            }

            try
            {
                using var aiStream = new MemoryStream(imageBytes);
                using var csStream = (cleanShaveBytes != null && cleanShaveBytes.Length > 0)
                    ? new MemoryStream(cleanShaveBytes)
                    : null;

                // GeminiJudgeService awaits _rateLimiter.AcquireAsync() and evaluates according to entryTrack
                var result = await _geminiService.JudgeMustacheAsync(
                    aiStream,
                    contentType,
                    entry.ContestantName,
                    csStream,
                    cleanShaveMime,
                    entryTrack,
                    cancellationToken: cancellationToken);

                if (InjectionDetector.IsInjectionAttempt(entry.ContestantName, out _))
                {
                    if (isCreative)
                    {
                        InjectionDetector.ApplyCreativeChallengeInjection(result);
                    }
                    else
                    {
                        InjectionDetector.RejectMainChallengeInjection(result);
                    }
                }

                entry.OverallScore = Math.Clamp(result.OverallScore, 0, 100);
                entry.DensityScore = Math.Clamp(result.DensityScore, 0, 10);
                entry.SymmetryScore = Math.Clamp(result.SymmetryScore, 0, 10);
                entry.SwaggerScore = Math.Clamp(result.SwaggerScore, 0, 10);
                if (!isCreative)
                {
                    if (result.GrowthScore > 0)
                    {
                        entry.GrowthScore = Math.Clamp(result.GrowthScore, 0, 100);
                    }
                    if (!string.IsNullOrWhiteSpace(result.GrowthAnalysis))
                    {
                        entry.GrowthAnalysis = result.GrowthAnalysis;
                    }
                    entry.IsSamePerson = result.IsSamePerson;
                    entry.IdentityMatchReason = result.IdentityMatchReason;
                }
                entry.IsWoodenSpoon = false;
                entry.WoodenSpoonReason = null;
                entry.InnovationScore = Math.Clamp(result.InnovationScore, 0, 10);
                entry.DedicationScore = Math.Clamp(result.DedicationScore, 0, 10);
                entry.FunninessScore = Math.Clamp(result.FunninessScore, 0, 10);
                if (!string.IsNullOrWhiteSpace(result.MustacheTitle))
                    entry.MustacheTitle = result.MustacheTitle;
                if (!string.IsNullOrWhiteSpace(result.StyleCategory))
                    entry.StyleCategory = result.StyleCategory;
                if (!string.IsNullOrWhiteSpace(result.Roast))
                    entry.RoastCommentary = result.Roast;
                if (!string.IsNullOrWhiteSpace(result.CelebrityTwin))
                    entry.CelebrityTwin = result.CelebrityTwin;
                if (!string.IsNullOrWhiteSpace(result.VerdictBadge))
                    entry.VerdictBadge = result.VerdictBadge;

                reanalysedCount++;

                updatedEntries.Add(new AdminEntryDto
                {
                    Id = entry.Id,
                    ContestantName = entry.ContestantName,
                    ImageUrl = entry.ImageUrl,
                    ThumbnailUrl = entry.ThumbnailUrl,
                    CleanShaveImageUrl = entry.CleanShaveImageUrl,
                    CompetitionType = entry.CompetitionType,
                    IsPrizeEligible = entry.User != null && (entry.User.LeaderboardPaid || (entry.User.AmountPaid.HasValue && entry.User.AmountPaid.Value >= 100)),
                    AmountDonated = entry.User?.AmountPaid ?? 0m,
                    OverallScore = entry.OverallScore,
                    DensityScore = entry.DensityScore,
                    SymmetryScore = entry.SymmetryScore,
                    SwaggerScore = entry.SwaggerScore,
                    GrowthScore = entry.GrowthScore,
                    GrowthAnalysis = entry.GrowthAnalysis,
                    IsSamePerson = entry.IsSamePerson,
                    IdentityMatchReason = entry.IdentityMatchReason,
                    IsWoodenSpoon = false,
                    WoodenSpoonReason = null,
                    InnovationScore = entry.InnovationScore,
                    DedicationScore = entry.DedicationScore,
                    FunninessScore = entry.FunninessScore,
                    MustacheTitle = entry.MustacheTitle,
                    StyleCategory = entry.StyleCategory,
                    Roast = entry.RoastCommentary,
                    CelebrityTwin = entry.CelebrityTwin,
                    VerdictBadge = entry.VerdictBadge,
                    CreatedAt = entry.CreatedAt,
                    IsHidden = entry.IsHidden
                });
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("rate limit") || ex.Message.Contains("high demand"))
            {
                var waitTime = _rateLimiter.GetTimeUntilNextWindow();
                rateLimitedCount = entries.Count - reanalysedCount;
                rateLimitReason = $"Rate limit reached: {ex.Message}";
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during re-analysis of entry {Id}", entry.Id);
            }
        }

        if (reanalysedCount > 0)
        {
            await _dbContext.SaveChangesAsync();
            InvalidateLeaderboardCache();
        }

        var remainingSeconds = (int)Math.Ceiling(_rateLimiter.GetTimeUntilNextWindow().TotalSeconds);
        var remainingQuota = _rateLimiter.GetRemainingRequests();

        if (reanalysedCount == 0 && rateLimitedCount > 0)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new ReanalyseResponseDto
            {
                Success = false,
                ReanalysedCount = 0,
                SkippedDueToRateLimit = rateLimitedCount,
                Message = rateLimitReason ?? $"Rate limit reached (maximum {_rateLimiter.MaxRequestsPerMinute} AI evaluations per minute). Please wait before trying again.",
                RemainingRequests = remainingQuota,
                SecondsUntilReset = remainingSeconds,
                UpdatedEntries = updatedEntries
            });
        }

        return Ok(new ReanalyseResponseDto
        {
            Success = true,
            ReanalysedCount = reanalysedCount,
            SkippedDueToRateLimit = rateLimitedCount,
            Message = rateLimitedCount > 0
                ? $"Re-analysed {reanalysedCount} entries. {rateLimitedCount} were deferred because the AI rate limit ({_rateLimiter.MaxRequestsPerMinute}/min) was reached. Try again in {remainingSeconds}s."
                : $"Successfully re-analysed {reanalysedCount} {(reanalysedCount == 1 ? "entry" : "entries")}.",
            RemainingRequests = remainingQuota,
            SecondsUntilReset = remainingSeconds,
            UpdatedEntries = updatedEntries
        });
    }

    /// <summary>
    /// Re-analyse a single entry by ID, respecting rate limiter queue.
    /// </summary>
    [HttpPost("admin/entry/{id:guid}/reanalyse")]
    public async Task<IActionResult> ReanalyseSingleEntry(Guid id, CancellationToken cancellationToken = default)
    {
        return await ReanalyseEntries(new ReanalyseRequestDto { Ids = new List<Guid> { id } }, cancellationToken);
    }

    /// <summary>
    /// Helper to identify whether an entry belongs to the Creative Mustache Challenge division.
    /// Uses the entry's explicit CompetitionType first (so admin track toggles are respected),
    /// falling back to the user's PreferredCompetition only when CompetitionType is unset.
    /// </summary>
    private static bool IsCreativeEntry(MustacheEntry e)
    {
        if (!string.IsNullOrWhiteSpace(e.CompetitionType))
        {
            var ct = e.CompetitionType.Trim();
            if (ct.Equals("CreativeMustache", StringComparison.OrdinalIgnoreCase) ||
                ct.Equals("Creative", StringComparison.OrdinalIgnoreCase) ||
                ct.Equals("CrazyHair", StringComparison.OrdinalIgnoreCase) ||
                ct.Contains("creative", StringComparison.OrdinalIgnoreCase) ||
                ct.Contains("hair", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (ct.Equals("Mustache", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        if (e.User != null && !string.IsNullOrWhiteSpace(e.User.PreferredCompetition))
        {
            var pc = e.User.PreferredCompetition.Trim();
            if (pc.Equals("CreativeMustache", StringComparison.OrdinalIgnoreCase) ||
                pc.Equals("Creative", StringComparison.OrdinalIgnoreCase) ||
                pc.Equals("CrazyHair", StringComparison.OrdinalIgnoreCase) ||
                pc.Contains("creative", StringComparison.OrdinalIgnoreCase) ||
                pc.Contains("hair", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
