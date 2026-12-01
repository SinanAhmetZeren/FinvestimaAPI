using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using FinvestimaAPI.Data;
using FinvestimaAPI.Dtos.ValuatorProDtos;
using FinvestimaAPI.Helpers;
using FinvestimaAPI.Models;
using FinvestimaAPI.Models.ValuatorPro;
using FinvestimaAPI.Services.ValuatorPro;
using FinvestimaAPI.Services.Ai;
using FinvestimaAPI.Services.EmailSender;

namespace FinvestimaAPI.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class ValuatorProController : ControllerBase
    {
        private readonly ITrialBalanceExtractionService _trialBalanceExtractionService;
        private readonly IComparableMultiplesJobService _comparableMultiplesJobService;
        private readonly DataContext _context;
        private readonly ILogger<ValuatorProController> _logger;
        private readonly UserManager<AppUser> _userManager;
        private readonly IEmailSender _emailSender;

        public ValuatorProController(ITrialBalanceExtractionService trialBalanceExtractionService, IComparableMultiplesJobService comparableMultiplesJobService, DataContext context, ILogger<ValuatorProController> logger, UserManager<AppUser> userManager, IEmailSender emailSender)
        {
            _trialBalanceExtractionService = trialBalanceExtractionService;
            _comparableMultiplesJobService = comparableMultiplesJobService;
            _context = context;
            _logger = logger;
            _userManager = userManager;
            _emailSender = emailSender;
        }

        // Task'a bağlı tüm verilere (mizan, varsayımlar, emsal çarpanlar vs.) erişimde, isteği
        // yapan kullanıcının o task'ın sahibi olup olmadığını doğrular (IDOR önlemi).
        private async Task<bool> UserOwnsTaskAsync(Guid valuationTaskId, string? userId)
        {
            if (userId == null) return false;
            return await _context.ValuationTasks.AnyAsync(t => t.Id == valuationTaskId && t.UserId == userId);
        }

        // ── Admin: müşteriye (ödeme/fatura teyit edildikten sonra) hesap + task açar ──────────
        public class AdminCreateUserRequest
        {
            public string Email { get; set; } = string.Empty;
            public string UserName { get; set; } = string.Empty;
            public string Password { get; set; } = string.Empty;
            public string Language { get; set; } = "tr";
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("admin/users")]
        public async Task<IActionResult> AdminCreateUser([FromBody] AdminCreateUserRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.UserName) || string.IsNullOrWhiteSpace(req.Password))
                return BadRequest("Email, UserName ve Password zorunlu.");

            var normalizedEmail = _userManager.NormalizeEmail(req.Email.Trim());
            var exists = await _userManager.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail);
            if (exists) return BadRequest("Bu email ile zaten bir kullanıcı var.");

            var user = new AppUser
            {
                Email = req.Email.Trim(),
                UserName = req.UserName.Trim(),
                EmailConfirmed = true,
                Confirmed = true,
                PublicId = Guid.NewGuid().ToString("N")[..10],
                Language = string.IsNullOrWhiteSpace(req.Language) ? "tr" : req.Language.Trim(),
            };
            var result = await _userManager.CreateAsync(user, req.Password);
            if (!result.Succeeded)
                return BadRequest(result.Errors);

            return Ok(new { user.Id, user.UserName, user.Email });
        }

        // ── Admin: kayıt olabilecek e-posta beyaz listesi ─────────────────────────
        public class AdminAddCreditEntryRequest
        {
            public string Email { get; set; } = string.Empty;
            public string? Note { get; set; }
            public int Credits { get; set; } = 1;
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("admin/credit-ledger")]
        public async Task<IActionResult> AdminAddCreditEntry([FromBody] AdminAddCreditEntryRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Email))
                return BadRequest("Email zorunlu.");
            if (req.Credits < 0)
                return BadRequest("Credits negatif olamaz.");

            var normalizedEmail = _userManager.NormalizeEmail(req.Email.Trim());
            var adminId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

            // Her "Ekle" ayrı bir defter satırı — mevcut email için de olsa yeni satır eklenir,
            // üzerine yazılmaz (bkz. CreditLedgerEntry.cs).
            var allowed = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                Email = req.Email.Trim(),
                NormalizedEmail = normalizedEmail!,
                Note = req.Note,
                AddedByUserId = adminId,
                Credits = req.Credits,
            };
            _context.CreditLedgerEntries.Add(allowed);
            await _context.SaveChangesAsync();
            return Ok(new { allowed.Id, allowed.Email, allowed.Note, allowed.CreatedAt, allowed.Credits });
        }

        // Email bazında gruplanmış bakiye + o bakiyeyi oluşturan tüm satırlar (hover döküm için).
        [Authorize(Roles = "Admin")]
        [HttpGet("admin/credit-ledger")]
        public async Task<IActionResult> AdminListCreditLedger()
        {
            var entries = await _context.CreditLedgerEntries
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => new { a.Id, a.Email, a.Note, a.CreatedAt, a.Credits })
                .ToListAsync();

            var grouped = entries
                .GroupBy(a => a.Email)
                .Select(g => new
                {
                    email = g.Key,
                    balance = g.Sum(x => x.Credits),
                    lastActivity = g.Max(x => x.CreatedAt),
                    entries = g.OrderByDescending(x => x.CreatedAt),
                })
                .OrderByDescending(g => g.lastActivity);

            return Ok(grouped);
        }

        [Authorize(Roles = "Admin")]
        [HttpDelete("admin/credit-ledger/{id}")]
        public async Task<IActionResult> AdminDeleteCreditEntry(Guid id)
        {
            var allowed = await _context.CreditLedgerEntries.FirstOrDefaultAsync(a => a.Id == id);
            if (allowed == null) return NotFound();
            _context.CreditLedgerEntries.Remove(allowed);
            await _context.SaveChangesAsync();
            return Ok();
        }

        // Kullanıcının kendi onay durumu + kredi bakiyesi — A0 (Kredi satın al) ekranı için.
        [HttpGet("me")]
        public async Task<IActionResult> Me()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var user = await _userManager.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return Unauthorized();

            var normalizedEmail = _userManager.NormalizeEmail(user.Email!.Trim());
            var creditBalance = await _context.CreditLedgerEntries
                .Where(a => a.NormalizedEmail == normalizedEmail)
                .SumAsync(a => (int?)a.Credits) ?? 0;

            return Ok(new { isApproved = user.IsApprovedForPurchase, creditBalance });
        }

        [Authorize(Roles = "Admin")]
        [HttpGet("admin/users")]
        public async Task<IActionResult> AdminListUsers()
        {
            var users = await _userManager.Users
                .OrderBy(u => u.UserName)
                .Select(u => new { u.Id, u.UserName, u.Email, u.Language, u.IsApprovedForPurchase })
                .ToListAsync();
            return Ok(users.Select(u => new { u.Id, u.UserName, u.Email, u.Language, isApproved = u.IsApprovedForPurchase }));
        }

        [Authorize(Roles = "Admin")]
        [HttpPut("admin/users/{userId}/approve")]
        public async Task<IActionResult> AdminApproveUser(string userId)
        {
            var user = await _userManager.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return NotFound();
            user.IsApprovedForPurchase = true;
            await _userManager.UpdateAsync(user);
            return Ok(new { user.Id, isApproved = user.IsApprovedForPurchase });
        }

        public class AdminUpdateUserLanguageRequest
        {
            public string Language { get; set; } = "tr";
        }

        [Authorize(Roles = "Admin")]
        [HttpPut("admin/users/{userId}/language")]
        public async Task<IActionResult> AdminUpdateUserLanguage(string userId, [FromBody] AdminUpdateUserLanguageRequest req)
        {
            var user = await _userManager.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return NotFound();
            user.Language = string.IsNullOrWhiteSpace(req.Language) ? "tr" : req.Language.Trim();
            await _userManager.UpdateAsync(user);
            return Ok(new { user.Id, user.Language });
        }

        public class OnboardingStartTaskRequest
        {
            public string CompanyName { get; set; } = string.Empty;
            public string? Website { get; set; }
            public string? Sector { get; set; }
            public string? SubSector { get; set; }
            public string? Employees { get; set; }
            public string? Revenue { get; set; }
            public string? Purpose { get; set; }
            public string ReportEmail { get; set; } = string.Empty;
            public string? FullName { get; set; }
            public string? Role { get; set; }
            public string? Phone { get; set; }
        }

        // ── A0: giriş yapmış kullanıcı kendi firmasını/task'ını ekliyor ───────────────────
        // Kod, hesap e-postasına değil, burada girilen ReportEmail'e gider. Aynı endpoint hem
        // ilk gönderimi hem "yeniden gönder"i karşılar: aynı kullanıcı + aynı ReportEmail için
        // bekleyen (task'sız) bir Company varsa resend sayılır (en fazla 3 kez, 1 dk / 3 dk
        // bekleme ile); yoksa yeni Company açılır ve kredi hemen burada düşülür.
        [HttpPost("onboarding/start-task")]
        public async Task<IActionResult> OnboardingStartTask([FromBody] OnboardingStartTaskRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.CompanyName)) return BadRequest("Firma adı zorunlu.");
            if (string.IsNullOrWhiteSpace(req.ReportEmail)) return BadRequest("Rapor e-postası zorunlu.");

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var user = await _userManager.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return Unauthorized();

            var reportEmail = req.ReportEmail.Trim();
            var pending = await _context.Companies
                .Where(c => c.OwnerUserId == userId && c.ReportEmail == reportEmail && c.ConfirmationCode != null && !c.ValuationTasks.Any())
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefaultAsync();

            Company company;
            if (pending != null)
            {
                if (pending.ConfirmationSendCount >= 3)
                    return BadRequest("Bu e-posta için en fazla 3 kez kod gönderilebilir. Lütfen rapor e-postasını kontrol edin veya bilgileri değiştirin.");
                var requiredWait = pending.ConfirmationSendCount == 1 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(3);
                var elapsed = DateTime.UtcNow - (pending.ConfirmationLastSentAt ?? DateTime.UtcNow);
                if (elapsed < requiredWait)
                    return BadRequest(new { code = "wait", error = $"Yeni kod isteyebilmek için {(int)Math.Ceiling((requiredWait - elapsed).TotalSeconds)} saniye bekleyin." });

                pending.Name = req.CompanyName.Trim();
                pending.Website = CorporateEmailChecker.WebsiteHost(req.Website) ?? req.Website?.Trim();
                pending.Sector = req.Sector?.Trim();
                pending.SubSector = req.SubSector?.Trim();
                pending.Employees = req.Employees?.Trim();
                pending.Revenue = req.Revenue?.Trim();
                pending.Purpose = req.Purpose?.Trim();
                pending.ContactFullName = req.FullName?.Trim();
                pending.ContactRole = req.Role?.Trim();
                pending.ContactPhone = req.Phone?.Trim();
                pending.ConfirmationSendCount += 1;
                pending.ConfirmationLastSentAt = DateTime.UtcNow;
                company = pending;
            }
            else
            {
                var normalizedEmail = _userManager.NormalizeEmail(user.Email!.Trim());
                var creditBalance = await _context.CreditLedgerEntries
                    .Where(a => a.NormalizedEmail == normalizedEmail)
                    .SumAsync(a => (int?)a.Credits) ?? 0;
                if (creditBalance <= 0)
                    return BadRequest(new { code = "no_access", error = "Yeni bir değerleme task'ı açabilmeniz için yöneticinizin size kredi tanımlaması gerekiyor." });

                company = new Company
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = userId,
                    Name = req.CompanyName.Trim(),
                    Website = CorporateEmailChecker.WebsiteHost(req.Website) ?? req.Website?.Trim(),
                    Sector = req.Sector?.Trim(),
                    SubSector = req.SubSector?.Trim(),
                    Employees = req.Employees?.Trim(),
                    Revenue = req.Revenue?.Trim(),
                    Purpose = req.Purpose?.Trim(),
                    ReportEmail = reportEmail,
                    ContactFullName = req.FullName?.Trim(),
                    ContactRole = req.Role?.Trim(),
                    ContactPhone = req.Phone?.Trim(),
                    ConfirmationSendCount = 1,
                    ConfirmationLastSentAt = DateTime.UtcNow,
                };
                _context.Companies.Add(company);
            }

            var code = new CodeGenerator().GenerateCode();
            company.ConfirmationCode = code;
            company.ConfirmationCodeExpiry = DateTime.UtcNow.AddMinutes(15);
            await _context.SaveChangesAsync();

            _ = Task.Run(async () =>
            {
                try { await _emailSender.SendConfirmationEmail(reportEmail, code, user.UserName ?? string.Empty); }
                catch (Exception ex) { _logger.LogError(ex, "OnboardingStartTask email failed. UserId={UserId}", user.Id); }
            });

            return Ok(new { ok = true });
        }

        public class OnboardingConfirmTaskRequest
        {
            public string Code { get; set; } = string.Empty;
        }

        [HttpPost("onboarding/confirm-task")]
        public async Task<IActionResult> OnboardingConfirmTask([FromBody] OnboardingConfirmTaskRequest req)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var user = await _userManager.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return Unauthorized();

            var company = await _context.Companies
                .Where(c => c.OwnerUserId == userId && c.ConfirmationCode != null && !c.ValuationTasks.Any())
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefaultAsync();
            if (company == null) return BadRequest("Önce bir doğrulama kodu isteyin.");
            if (company.ConfirmationCodeExpiry == null || DateTime.UtcNow > company.ConfirmationCodeExpiry)
                return BadRequest("Kodun süresi doldu. Yeni kod isteyin.");
            if (req.Code != company.ConfirmationCode)
                return BadRequest("Kod hatalı.");

            var normalizedEmail = _userManager.NormalizeEmail(user.Email!.Trim());
            var creditBalance = await _context.CreditLedgerEntries
                .Where(a => a.NormalizedEmail == normalizedEmail)
                .SumAsync(a => (int?)a.Credits) ?? 0;
            if (creditBalance <= 0)
                return BadRequest(new { code = "no_access", error = "Yeni bir değerleme task'ı açabilmeniz için yöneticinizin size kredi tanımlaması gerekiyor." });

            company.ConfirmationCode = null;
            company.ConfirmationCodeExpiry = null;
            company.ConfirmationSendCount = 0;
            company.ConfirmationLastSentAt = null;

            var task = new ValuationTask { Id = Guid.NewGuid(), CompanyId = company.Id, Title = "Değerleme", UserId = userId };
            _context.ValuationTasks.Add(task);

            _context.CreditLedgerEntries.Add(new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                Email = user.Email!,
                NormalizedEmail = normalizedEmail!,
                Note = "Task oluşturuldu: " + company.Name,
                AddedByUserId = userId,
                Credits = -1,
            });

            await _context.SaveChangesAsync();
            return Ok(new { task.Id, companyName = company.Name });
        }

        public class AdminCreateTaskRequest
        {
            public string UserId { get; set; } = string.Empty;
            public string CompanyName { get; set; } = string.Empty;
            public string? TaskTitle { get; set; }
            public AccountingStandard AccountingStandard { get; set; } = AccountingStandard.Tekduzen;
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("admin/valuation-tasks")]
        public async Task<IActionResult> AdminCreateTask([FromBody] AdminCreateTaskRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.UserId) || string.IsNullOrWhiteSpace(req.CompanyName))
                return BadRequest("UserId ve CompanyName zorunlu.");

            var targetUser = await _userManager.Users.FirstOrDefaultAsync(u => u.Id == req.UserId);
            if (targetUser == null) return NotFound("Kullanıcı bulunamadı.");

            var company = new Company { Id = Guid.NewGuid(), Name = req.CompanyName };
            _context.Companies.Add(company);

            var task = new ValuationTask { Id = Guid.NewGuid(), CompanyId = company.Id, Title = req.TaskTitle ?? "Değerleme", UserId = req.UserId, AccountingStandard = req.AccountingStandard };
            _context.ValuationTasks.Add(task);

            await _context.SaveChangesAsync();
            return Ok(new { task.Id, task.Title, companyName = company.Name, accountingStandard = task.AccountingStandard.ToString() });
        }

        [Authorize(Roles = "Admin")]
        [HttpGet("admin/valuation-tasks")]
        public async Task<IActionResult> AdminListTasks()
        {
            var tasks = await _context.ValuationTasks
                .Include(t => t.Company)
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => new { t.Id, t.Title, t.UserId, t.CreatedAt, companyName = t.Company!.Name, accountingStandard = t.AccountingStandard.ToString() })
                .ToListAsync();
            return Ok(tasks);
        }

        // Müşteri giriş yapınca kendisine atanmış task'ları burada görür — kendisi task açmaz.
        [HttpGet("my-valuation-tasks")]
        public async Task<IActionResult> GetMyValuationTasks()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId == null) return Unauthorized();

            var tasks = await _context.ValuationTasks
                .Include(t => t.Company)
                .Where(t => t.UserId == userId)
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => new { t.Id, t.Title, companyName = t.Company!.Name, accountingStandard = t.AccountingStandard.ToString() })
                .ToListAsync();
            return Ok(tasks);
        }

        // Dosyayı alır, bir TrialBalanceExtractionJob açar ve hemen jobId döner. Gemini çağrısı
        // ve DB yazımı arka planda (TrialBalanceExtractionService) yapılır.
        // valuationTaskId verilirse o işe yüklenir; verilmezse companyId (+ yeni bir task) ya da
        // companyName (+ yeni company + yeni task) ile yeni bir ValuationTask açılır.
        [HttpPost("upload-trial-balance")]
        [RequestSizeLimit(20_000_000)]
        public async Task<IActionResult> UploadTrialBalance(IFormFile file, [FromForm] Guid? valuationTaskId, [FromForm] Guid? companyId, [FromForm] string? companyName, [FromForm] string? taskTitle, [FromForm] int? maxCodeDigits)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file uploaded.");

            var allowedExtensions = new[] { ".xlsx", ".xls", ".csv", ".pdf" };
            var extension = Path.GetExtension(file.FileName);
            if (!allowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                return BadRequest("Desteklenmeyen dosya türü. Yalnızca .xlsx, .xls, .csv veya .pdf yükleyebilirsiniz.");

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId == null)
                return Unauthorized();

            ValuationTask? task = valuationTaskId.HasValue
                ? await _context.ValuationTasks.FirstOrDefaultAsync(t => t.Id == valuationTaskId.Value)
                : null;

            if (valuationTaskId.HasValue && task == null)
                return NotFound("ValuationTask bulunamadı.");

            if (task != null && task.UserId != userId)
                return Forbid();

            if (task == null)
            {
                var company = companyId.HasValue
                    ? await _context.Companies.FirstOrDefaultAsync(c => c.Id == companyId.Value)
                    : null;

                if (companyId.HasValue && company == null)
                    return NotFound("Company bulunamadı.");

                if (company == null)
                {
                    company = new Company { Id = Guid.NewGuid(), Name = companyName ?? "Yeni Firma" };
                    _context.Companies.Add(company);
                }

                task = new ValuationTask { Id = Guid.NewGuid(), CompanyId = company.Id, Title = taskTitle ?? "Değerleme", UserId = userId };
                _context.ValuationTasks.Add(task);
            }

            var fileName = file.FileName;
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var bytes = ms.ToArray();
            var mimeType = file.ContentType;

            if (fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".xls", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var text = ExcelTextExtractor.ExtractAsText(bytes, fileName);
                    text = MizanDepthFilter.RemoveDeepestSubAccounts(text, maxCodeDigits ?? 7);
                    bytes = System.Text.Encoding.UTF8.GetBytes(text);
                    mimeType = "text/csv";
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to parse Excel file {FileName}", fileName);
                    return BadRequest("Could not read the Excel file. Make sure it's a valid .xls or .xlsx file.");
                }
            }
            else if (string.IsNullOrWhiteSpace(mimeType) || mimeType == "application/octet-stream")
            {
                mimeType = fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? "text/csv" : "application/pdf";
            }

            var job = new TrialBalanceExtractionJob { Id = Guid.NewGuid(), ValuationTaskId = task.Id, UserId = userId, FileName = fileName, Status = ExtractionJobStatus.Pending };
            _context.TrialBalanceExtractionJobs.Add(job);
            await _context.SaveChangesAsync();

            _ = Task.Run(() => _trialBalanceExtractionService.ProcessJobAsync(job.Id, task.Id, bytes, mimeType));

            return Accepted(new { jobId = job.Id, valuationTaskId = task.Id });
        }

        [HttpGet("upload-trial-balance/{jobId}")]
        public async Task<IActionResult> GetUploadJob(Guid jobId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId == null)
                return Unauthorized();

            var job = await _context.TrialBalanceExtractionJobs.FirstOrDefaultAsync(j => j.Id == jobId);

            if (job == null)
                return NotFound();

            if (job.UserId != userId)
                return Forbid();

            return Ok(new
            {
                jobId = job.Id,
                valuationTaskId = job.ValuationTaskId,
                status = job.Status.ToString(),
                errorMessage = job.ErrorMessage,
                result = job.ResultJson != null ? JsonSerializer.Deserialize<JsonElement>(job.ResultJson) : (JsonElement?)null,
            });
        }

        public class ManualEditRequest
        {
            public Guid ValuationTaskId { get; set; }
            public int Year { get; set; }
            public string Code { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public decimal Debit { get; set; }
            public decimal Credit { get; set; }
            // GAAP: düzeltilen hesabın gölge kodu Code alanına, hangi orijinal hesabın
            // düzeltildiği buraya gelir — boşsa Tekdüzen akışı (bkz. GaapAccountGrouper).
            public string? OriginalCode { get; set; }
            public string? OriginalName { get; set; }
        }

        // Kullanıcının mizan ızgarasında elle düzelttiği bir hesabı yeni bir satır olarak ekler —
        // eski satırların üzerine yazmaz, tıpkı yeniden yükleme gibi (bkz. TrialBalanceAccount.CreatedAt).
        // En son CreatedAt kazandığı için bu satır otomatik güncel sayılır; sonraki bir dosya
        // yüklemesi bunu bilerek ezebilir (kilitli değil).
        [HttpPost("trial-balance-accounts/manual-edit")]
        public async Task<IActionResult> ManualEdit([FromBody] ManualEditRequest req)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(req.ValuationTaskId, userId)) return Forbid();

            _logger.LogWarning("[ManualEdit] received valuationTaskId={ValuationTaskId} year={Year} code={Code}", req.ValuationTaskId, req.Year, req.Code);
            var year = await _context.TrialBalanceYears
                .FirstOrDefaultAsync(y => y.ValuationTaskId == req.ValuationTaskId && y.Year == req.Year);
            if (year == null)
            {
                _logger.LogWarning("[ManualEdit] no TrialBalanceYear found for valuationTaskId={ValuationTaskId} year={Year}", req.ValuationTaskId, req.Year);
                return NotFound("TrialBalanceYear bulunamadı.");
            }

            var net = req.Debit - req.Credit;
            var row = new TrialBalanceAccount
            {
                Id = Guid.NewGuid(),
                ValuationTaskId = req.ValuationTaskId,
                TrialBalanceYearId = year.Id,
                Code = req.Code,
                Name = req.Name,
                Debit = req.Debit,
                Credit = req.Credit,
                DebitBalance = Math.Max(net, 0),
                CreditBalance = Math.Max(-net, 0),
                IsManualOverride = true,
                CreatedAt = DateTime.UtcNow,
                OriginalCode = req.OriginalCode,
                OriginalName = req.OriginalName,
            };
            _context.TrialBalanceAccounts.Add(row);
            await _context.SaveChangesAsync();

            return Ok(new { row.Id, row.CreatedAt });
        }

        public class ContributionClassificationItem
        {
            public string Code { get; set; } = string.Empty;
            public string? ContributionClass { get; set; }
            public bool IsManual { get; set; }
        }

        public class SaveContributionClassificationsRequest
        {
            public Guid ValuationTaskId { get; set; }
            public int Year { get; set; }
            public List<ContributionClassificationItem> Items { get; set; } = new();
        }

        // Katkı seviyeleri (Statements.jsx) sınıflandırmasını kaydeder — hem otomatik (classify()
        // çıktısı) hem elle değiştirilen satırlar buraya gelir. O kod için EN GÜNCEL satır üzerinde
        // (yeni satır eklemeden) güncellenir; yeni bir mizan yüklemesi geldiğinde elle olanlar
        // TrialBalanceExtractionService tarafından yeni satıra taşınır.
        [HttpPut("trial-balance-accounts/contribution-classifications")]
        public async Task<IActionResult> SaveContributionClassifications([FromBody] SaveContributionClassificationsRequest req)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(req.ValuationTaskId, userId)) return Forbid();

            var year = await _context.TrialBalanceYears.Include(y => y.TrialBalanceAccounts)
                .FirstOrDefaultAsync(y => y.ValuationTaskId == req.ValuationTaskId && y.Year == req.Year);
            if (year == null) return NotFound("TrialBalanceYear bulunamadı.");

            // ResolveLatest DTO'ya kopyalıyor (EF tarafından izlenmiyor) — burada doğrudan entity
            // üzerinde en güncel satırı (CreatedAt'e göre) bulup onu değiştiriyoruz.
            var latestByCode = year.TrialBalanceAccounts
                .GroupBy(r => r.Code)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CreatedAt).First());

            foreach (var item in req.Items)
            {
                if (!latestByCode.TryGetValue(item.Code, out var row)) continue;
                // Elle değiştirilmiş bir satırı, otomatik (isManual=false) bir senkron asla ezmesin —
                // sadece kullanıcı o satırı tekrar değiştirdiğinde (item.IsManual=true) güncellenir.
                if (row.ContributionClassIsManual && !item.IsManual) continue;
                row.ContributionClass = item.ContributionClass;
                row.ContributionClassIsManual = item.IsManual;
            }
            await _context.SaveChangesAsync();

            return Ok();
        }

        // Bir yılı task'tan tamamen kaldırır (soft-delete) — hücre bazlı düzeltmeden farklı,
        // yanlış/istenmeyen bir yükleme tamamen geri çekilmek istendiğinde kullanılır.
        [HttpPost("valuation-tasks/{valuationTaskId}/years/{year}/remove")]
        public async Task<IActionResult> RemoveYear(Guid valuationTaskId, int year)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var ty = await _context.TrialBalanceYears
                .Include(y => y.ValuationTask)
                .FirstOrDefaultAsync(y => y.ValuationTaskId == valuationTaskId && y.Year == year);
            if (ty == null) return NotFound();
            if (ty.ValuationTask?.UserId != userId) return Forbid();

            ty.IsRemoved = true;
            await _context.SaveChangesAsync();
            return Ok();
        }

        // L6'daki "Emsal çarpanlar" tablosunu Gemini ile üretir. Arama+yapılandırma 50s+ sürebiliyor
        // (bkz. GeminiService.GetComparableMultiplesAsync) — tek senkron istek yerine, mizan
        // yüklemesiyle aynı async job + polling deseni kullanılıyor.
        [HttpPost("comparable-multiples")]
        public async Task<IActionResult> StartComparableMultiples([FromBody] ComparableMultiplesRequestDto req)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(req.ValuationTaskId, userId)) return Forbid();

            var job = new ComparableMultiplesJob
            {
                Id = Guid.NewGuid(),
                ValuationTaskId = req.ValuationTaskId,
                UserId = userId,
                SectorSubSector = req.SectorSubSector,
                YearlySales = req.YearlySales,
                Region = req.Region,
                Country = req.Country,
                Ebitda = req.Ebitda,
                Language = req.Language,
                Status = ExtractionJobStatus.Pending,
            };
            _context.ComparableMultiplesJobs.Add(job);
            await _context.SaveChangesAsync();

            _ = Task.Run(() => _comparableMultiplesJobService.ProcessJobAsync(job.Id));

            return Accepted(new { jobId = job.Id });
        }

        [HttpGet("comparable-multiples/{jobId}")]
        public async Task<IActionResult> GetComparableMultiplesJob(Guid jobId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var job = await _context.ComparableMultiplesJobs.FirstOrDefaultAsync(j => j.Id == jobId);
            if (job == null)
                return NotFound();
            if (job.UserId != userId)
                return Forbid();

            return Ok(new
            {
                jobId = job.Id,
                status = job.Status.ToString(),
                errorMessage = job.ErrorMessage,
                result = job.ResultJson != null ? JsonSerializer.Deserialize<JsonElement>(job.ResultJson) : (JsonElement?)null,
            });
        }

        // Sayfa yenilendiğinde son tamamlanmış araştırmayı geri göstermek için — jobId bilmeye
        // gerek yok, task'a göre en son Completed job'u döner (yoksa result:null).
        [HttpGet("valuation-tasks/{valuationTaskId}/comparable-multiples/latest")]
        public async Task<IActionResult> GetLatestComparableMultiplesJob(Guid valuationTaskId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(valuationTaskId, userId)) return Forbid();

            var job = await _context.ComparableMultiplesJobs
                .Where(j => j.ValuationTaskId == valuationTaskId && j.Status == ExtractionJobStatus.Completed)
                .OrderByDescending(j => j.CreatedAt)
                .FirstOrDefaultAsync();

            if (job == null)
                return Ok(new { jobId = (Guid?)null, result = (JsonElement?)null });

            return Ok(new
            {
                jobId = job.Id,
                result = job.ResultJson != null ? JsonSerializer.Deserialize<JsonElement>(job.ResultJson) : (JsonElement?)null,
            });
        }

        // L6 Emsal çarpanlar tablosu — task başına kalıcı, boş başlar. "Kullan"/elle girilen
        // satırlar sadece UI'da tutulur, "Kaydet" ile PUT edilince burada TÜM tablo değiştirilir.
        [HttpGet("valuation-tasks/{valuationTaskId}/comparable-multiples-table")]
        public async Task<IActionResult> GetComparableMultiplesTable(Guid valuationTaskId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(valuationTaskId, userId)) return Forbid();

            var rows = await _context.ComparableMultiplesTableRows
                .Where(r => r.ValuationTaskId == valuationTaskId)
                .OrderBy(r => r.SortOrder)
                .Select(r => new { r.Id, r.Category, r.RangeLow, r.RangeHigh, r.Median, r.Vintage, r.SourceBasis, r.SourceUrl, r.IsEstimate })
                .ToListAsync();
            return Ok(rows);
        }

        [HttpPut("valuation-tasks/{valuationTaskId}/comparable-multiples-table")]
        public async Task<IActionResult> SaveComparableMultiplesTable(Guid valuationTaskId, [FromBody] List<ComparableMultiplesTableRowDto> rows)
        {
            var task = await _context.ValuationTasks.FirstOrDefaultAsync(t => t.Id == valuationTaskId);
            if (task == null)
                return NotFound("ValuationTask bulunamadı.");
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (task.UserId != userId) return Forbid();

            var existing = await _context.ComparableMultiplesTableRows.Where(r => r.ValuationTaskId == valuationTaskId).ToListAsync();
            _context.ComparableMultiplesTableRows.RemoveRange(existing);

            var newRows = rows.Select((r, i) => new ComparableMultiplesTableRow
            {
                Id = Guid.NewGuid(),
                ValuationTaskId = valuationTaskId,
                Category = r.Category,
                RangeLow = r.RangeLow,
                RangeHigh = r.RangeHigh,
                Median = r.Median,
                Vintage = r.Vintage,
                SourceBasis = r.SourceBasis,
                SourceUrl = r.SourceUrl,
                IsEstimate = r.IsEstimate,
                SortOrder = i,
            }).ToList();
            _context.ComparableMultiplesTableRows.AddRange(newRows);

            await _context.SaveChangesAsync();
            return Ok(newRows.Select(r => new { r.Id, r.Category, r.RangeLow, r.RangeHigh, r.Median, r.Vintage, r.SourceBasis, r.SourceUrl, r.IsEstimate }));
        }

        // L4 "Geri eklemeler" — task başına kalıcı liste, ComparableMultiplesTableRow ile aynı
        // desen: "Kaydet" her seferinde TÜM listeyi değiştirir.
        [HttpGet("valuation-tasks/{valuationTaskId}/addbacks")]
        public async Task<IActionResult> GetAddbacks(Guid valuationTaskId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(valuationTaskId, userId)) return Forbid();

            var rows = await _context.ValuationAddbacks
                .Where(r => r.ValuationTaskId == valuationTaskId)
                .OrderBy(r => r.SortOrder)
                .Select(r => new { r.Id, r.Name, r.Description, r.Year, r.Amount, r.Currency, r.HasEvidence, r.IsActive })
                .ToListAsync();
            return Ok(rows);
        }

        [HttpPut("valuation-tasks/{valuationTaskId}/addbacks")]
        public async Task<IActionResult> SaveAddbacks(Guid valuationTaskId, [FromBody] List<ValuationAddbackDto> rows)
        {
            var task = await _context.ValuationTasks.FirstOrDefaultAsync(t => t.Id == valuationTaskId);
            if (task == null)
                return NotFound("ValuationTask bulunamadı.");
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (task.UserId != userId) return Forbid();

            var existing = await _context.ValuationAddbacks.Where(r => r.ValuationTaskId == valuationTaskId).ToListAsync();
            _context.ValuationAddbacks.RemoveRange(existing);

            var newRows = rows.Select((r, i) => new ValuationAddback
            {
                Id = Guid.NewGuid(),
                ValuationTaskId = valuationTaskId,
                Name = r.Name,
                Description = r.Description,
                Year = r.Year,
                Amount = r.Amount,
                Currency = r.Currency,
                HasEvidence = r.HasEvidence,
                IsActive = r.IsActive,
                SortOrder = i,
            }).ToList();
            _context.ValuationAddbacks.AddRange(newRows);

            await _context.SaveChangesAsync();
            return Ok(newRows.Select(r => new { r.Id, r.Name, r.Description, r.Year, r.Amount, r.Currency, r.HasEvidence, r.IsActive }));
        }

        // L4 "Amortisman" elle giriş listesi — task+yıl başına tek tutar, aynı tam-liste-değiştir
        // deseni (addbacks gibi).
        [HttpGet("valuation-tasks/{valuationTaskId}/depreciation-overrides")]
        public async Task<IActionResult> GetDepreciationOverrides(Guid valuationTaskId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(valuationTaskId, userId)) return Forbid();

            var rows = await _context.DepreciationOverrides
                .Where(r => r.ValuationTaskId == valuationTaskId)
                .Select(r => new { r.Year, r.Amount })
                .ToListAsync();
            return Ok(rows);
        }

        [HttpPut("valuation-tasks/{valuationTaskId}/depreciation-overrides")]
        public async Task<IActionResult> SaveDepreciationOverrides(Guid valuationTaskId, [FromBody] List<DepreciationOverrideDto> rows)
        {
            var task = await _context.ValuationTasks.FirstOrDefaultAsync(t => t.Id == valuationTaskId);
            if (task == null)
                return NotFound("ValuationTask bulunamadı.");
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (task.UserId != userId) return Forbid();

            var existing = await _context.DepreciationOverrides.Where(r => r.ValuationTaskId == valuationTaskId).ToListAsync();
            _context.DepreciationOverrides.RemoveRange(existing);

            var newRows = rows.Select(r => new DepreciationOverride
            {
                Id = Guid.NewGuid(),
                ValuationTaskId = valuationTaskId,
                Year = r.Year,
                Amount = r.Amount,
            }).ToList();
            _context.DepreciationOverrides.AddRange(newRows);

            await _context.SaveChangesAsync();
            return Ok(newRows.Select(r => new { r.Year, r.Amount }));
        }

        // L5/L6 "Varsayımlar" — task başına tek JSON blob (frontend'deki `asm` objesiyle birebir).
        // Mizan ilk yüklenip varsayılanlar hesaplandığında otomatik yazılır; elle değişiklikler
        // "Kaydet" ile üzerine yazar.
        [HttpGet("valuation-tasks/{valuationTaskId}/assumptions")]
        public async Task<IActionResult> GetAssumptions(Guid valuationTaskId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await UserOwnsTaskAsync(valuationTaskId, userId)) return Forbid();

            var row = await _context.ValuationAssumptions.FirstOrDefaultAsync(r => r.ValuationTaskId == valuationTaskId);
            if (row == null) return Ok(new { assumptions = (JsonElement?)null });
            return Ok(new { assumptions = JsonSerializer.Deserialize<JsonElement>(row.AssumptionsJson) });
        }

        public class SaveAssumptionsRequest
        {
            public JsonElement Assumptions { get; set; }
        }

        [HttpPut("valuation-tasks/{valuationTaskId}/assumptions")]
        public async Task<IActionResult> SaveAssumptions(Guid valuationTaskId, [FromBody] SaveAssumptionsRequest req)
        {
            var task = await _context.ValuationTasks.FirstOrDefaultAsync(t => t.Id == valuationTaskId);
            if (task == null)
                return NotFound("ValuationTask bulunamadı.");
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (task.UserId != userId) return Forbid();

            var row = await _context.ValuationAssumptions.FirstOrDefaultAsync(r => r.ValuationTaskId == valuationTaskId);
            var json = JsonSerializer.Serialize(req.Assumptions);
            if (row == null)
            {
                row = new Models.ValuatorPro.ValuationAssumptions { Id = Guid.NewGuid(), ValuationTaskId = valuationTaskId, AssumptionsJson = json };
                _context.ValuationAssumptions.Add(row);
            }
            else
            {
                row.AssumptionsJson = json;
                row.UpdatedAt = DateTime.UtcNow;
            }
            await _context.SaveChangesAsync();
            return Ok();
        }

        // L5/L6 varsayımlarını backend'in kendi motoruyla (ValuationEngine — frontend'deki
        // buildHistory/baseYear/defaultAssumptions'ın C# portu) hesaplayıp kaydeder. Mizan
        // yüklenince ve "Varsayımları baza döndür" denince burası çağrılır — elle girilen
        // büyüme/maliyet hedefleri burada HESAPLANMAZ (formülü yok), sadece "Kaydet" ile
        // (SaveAssumptions) olduğu gibi yazılır.
        [HttpPost("valuation-tasks/{valuationTaskId}/compute-assumptions")]
        public async Task<IActionResult> ComputeAssumptions(Guid valuationTaskId)
        {
            var task = await _context.ValuationTasks.FirstOrDefaultAsync(t => t.Id == valuationTaskId);
            if (task == null) return NotFound("ValuationTask bulunamadı.");
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (task.UserId != userId) return Forbid();
            if (task.AccountingStandard == AccountingStandard.UsGaap)
                return BadRequest("Bu hesaplama sadece Tekdüzen task'ları için geçerli.");

            var json = await ValuationAssumptionsService.ComputeAndSaveAsync(_context, valuationTaskId);
            if (json == null) return Ok(new { assumptions = (object?)null });
            return Ok(new { assumptions = JsonSerializer.Deserialize<JsonElement>(json) });
        }

        public class ReassignGaapAccountRequest
        {
            // Düzeltilecek hesabı orijinal kod/isimle buluruz (gölge kodla değil — kullanıcı
            // gölge kodu hiç görmüyor). newCode, kullanıcının GAAP kalem isimlerinden seçtiği
            // karşılığın gölge kodudur (frontend bu çeviriyi yapıp gönderir).
            public string? OriginalCode { get; set; }
            public string? OriginalName { get; set; }
            public string NewCode { get; set; } = string.Empty;
        }

        // GAAP'ta Gemini'nin yanlış sınıflandırdığı bir hesabı kullanıcının elle düzeltmesi —
        // o yılda, verilen orijinal kod/isme sahip EN GÜNCEL satır(lar)ı (GaapAccountGrouper'ın
        // "current" kümesiyle aynı mantık) bulur, gölge kodunu değiştirir.
        [HttpPost("valuation-tasks/{valuationTaskId}/years/{year}/gaap-accounts/reassign")]
        public async Task<IActionResult> ReassignGaapAccount(Guid valuationTaskId, int year, [FromBody] ReassignGaapAccountRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.NewCode)) return BadRequest("NewCode zorunlu.");

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var ty = await _context.TrialBalanceYears
                .Include(y => y.ValuationTask)
                .Include(y => y.TrialBalanceAccounts)
                .FirstOrDefaultAsync(y => y.ValuationTaskId == valuationTaskId && y.Year == year);
            if (ty == null) return NotFound();
            if (ty.ValuationTask?.UserId != userId) return Forbid();
            if (ty.ValuationTask?.AccountingStandard != AccountingStandard.UsGaap) return BadRequest("Bu endpoint sadece GAAP task'ları için geçerli.");

            var matches = ty.TrialBalanceAccounts
                .Where(a => a.OriginalCode == req.OriginalCode && a.OriginalName == req.OriginalName)
                .ToList();
            if (matches.Count == 0) return NotFound("Belirtilen orijinal hesap bulunamadı.");

            var latestCreatedAt = matches.Max(a => a.CreatedAt);
            var current = matches.Where(a => a.CreatedAt == latestCreatedAt).ToList();
            foreach (var a in current)
            {
                a.Code = req.NewCode;
                a.IsManualOverride = true;
            }

            await _context.SaveChangesAsync();
            return Ok(new { updated = current.Count });
        }

        [HttpGet("valuation-tasks/{valuationTaskId}")]
        public async Task<IActionResult> GetValuationTask(Guid valuationTaskId)
        {
            var task = await _context.ValuationTasks
                .Include(t => t.Company)
                .Include(t => t.TrialBalanceYears).ThenInclude(y => y.TrialBalanceAccounts)
                .Include(t => t.MonthlySalesObject).ThenInclude(o => o!.MonthlySalesRows)
                .FirstOrDefaultAsync(t => t.Id == valuationTaskId);

            if (task == null)
                return NotFound();

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdmin = User.IsInRole("Admin");
            if (task.UserId != userId && !isAdmin)
                return Forbid();

            return Ok(new
            {
                task.Id,
                task.Title,
                companyId = task.CompanyId,
                companyName = task.Company?.Name,
                companyWebsite = task.Company?.Website,
                companySector = task.Company?.Sector,
                companySubSector = task.Company?.SubSector,
                companyEmployees = task.Company?.Employees,
                companyRevenue = task.Company?.Revenue,
                companyPurpose = task.Company?.Purpose,
                companyReportEmail = task.Company?.ReportEmail,
                companyContactFullName = task.Company?.ContactFullName,
                companyContactRole = task.Company?.ContactRole,
                companyContactPhone = task.Company?.ContactPhone,
                accountingStandard = task.AccountingStandard.ToString(),
                years = task.TrialBalanceYears.Where(y => !y.IsRemoved).Select(y =>
                {
                    if (task.AccountingStandard == AccountingStandard.UsGaap)
                    {
                        // GAAP'ta derinlik yok — gölge koda göre grupla, aynı yüklemedeki farklı
                        // orijinal hesapları topla, UI/düzeltme için orijinal kaynakları sakla.
                        var groups = GaapAccountGrouper.Group(y.TrialBalanceAccounts);
                        return new
                        {
                            y.Year,
                            y.Months,
                            y.IsPartial,
                            y.FileName,
                            Status = y.Status.ToString(),
                            y.ErrorMessage,
                            accounts = groups.Select(g => new { g.Code, g.Name, g.Debit, g.Credit, g.DebitBalance, g.CreditBalance, DepthMismatch = false, VersionConflict = false, g.IsManualOverride, sources = (object?)g.Sources.Select(s => new { s.OriginalCode, s.OriginalName, s.Debit, s.Credit, s.DebitBalance, s.CreditBalance }) }),
                            subAccounts = (object?)null,
                        };
                    }

                    // DB'de ham (her derinlikteki, her yüklemeden) satırlar duruyor. Okuma anında:
                    // 1) koda göre en güncel versiyon seçilir (eski yüklemelerin üzerine yazılmaz,
                    //    sadece hangisi gösterileceğine burada karar verilir),
                    // 2) 3'lü seviyeye kümülenir ve derinlik mismatch kontrolü yapılır.
                    var resolved = TrialBalanceVersionResolver.ResolveLatest(y.TrialBalanceAccounts);
                    var conflictRoots = resolved.Where(r => r.HasMultipleVersions)
                        .Select(r => r.Row.Code.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0])
                        .ToHashSet();

                    var aggregated = TrialBalanceDepthAggregator.Aggregate(resolved.Select(r => r.Row).ToList());
                    foreach (var a in aggregated)
                        if (conflictRoots.Contains(a.Code)) a.VersionConflict = true;

                    // Katkı seviyeleri (Statements.jsx) 6/7 sınıfı hesapların 3 haneden derin kırılımını
                    // kullanır — accounts her zaman 3'lü kök seviyesinde olduğu için bu derin satırları
                    // ayrı bir alanda, ham haliyle (kümelenmeden) gönderiyoruz.
                    var subAccounts = resolved
                        .Where(r => r.Row.Code.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 1
                            && (r.Row.Code.TrimStart().StartsWith("6") || r.Row.Code.TrimStart().StartsWith("7")))
                        .Select(r => r.Row);

                    return new
                    {
                        y.Year,
                        y.Months,
                        y.IsPartial,
                        y.FileName,
                        Status = y.Status.ToString(),
                        y.ErrorMessage,
                        accounts = aggregated.Select(a => new { a.Code, a.Name, a.Debit, a.Credit, a.DebitBalance, a.CreditBalance, a.DepthMismatch, a.VersionConflict, a.IsManualOverride, sources = (object?)null }),
                        subAccounts = (object?)subAccounts.Select(r => new { r.Code, r.Name, r.Debit, r.Credit, r.DebitBalance, r.CreditBalance, r.ContributionClass, r.ContributionClassIsManual }),
                    };
                }),
                monthlySales = (task.MonthlySalesObject != null && !task.MonthlySalesObject.IsRemoved)
                    ? task.MonthlySalesObject.MonthlySalesRows
                        // Aynı (Year, Month) için birden fazla yükleme olabilir — en güncel (CreatedAt) kazanır.
                        .GroupBy(r => (r.Year, r.Month))
                        .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
                        .OrderBy(r => r.Year).ThenBy(r => r.Month)
                        .Select(r => new { r.Year, r.Month, r.Currency, r.Revenue, r.MaterialCost, r.Opex, r.IsManualOverride })
                    : null,
            });
        }

        public class UpdateCompanyProfileRequest
        {
            public string CompanyName { get; set; } = string.Empty;
            public string? Website { get; set; }
            public string? Sector { get; set; }
            public string? SubSector { get; set; }
            public string? Employees { get; set; }
            public string? Revenue { get; set; }
            public string? Purpose { get; set; }
            public string? ReportEmail { get; set; }
            public string? ContactFullName { get; set; }
            public string? ContactRole { get; set; }
            public string? ContactPhone { get; set; }
        }

        [HttpPut("valuation-tasks/{valuationTaskId}/company-profile")]
        public async Task<IActionResult> UpdateCompanyProfile(Guid valuationTaskId, [FromBody] UpdateCompanyProfileRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.CompanyName)) return BadRequest("Firma unvanı zorunlu.");

            var task = await _context.ValuationTasks.Include(t => t.Company).FirstOrDefaultAsync(t => t.Id == valuationTaskId);
            if (task == null) return NotFound();

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var isAdmin = User.IsInRole("Admin");
            if (task.UserId != userId && !isAdmin) return Forbid();
            if (task.Company == null) return NotFound("Firma bulunamadı.");

            task.Company.Name = req.CompanyName.Trim();
            task.Company.Website = CorporateEmailChecker.WebsiteHost(req.Website) ?? req.Website?.Trim();
            task.Company.Sector = req.Sector?.Trim();
            task.Company.SubSector = req.SubSector?.Trim();
            task.Company.Employees = req.Employees?.Trim();
            task.Company.Revenue = req.Revenue?.Trim();
            task.Company.Purpose = req.Purpose?.Trim();
            task.Company.ReportEmail = req.ReportEmail?.Trim();
            task.Company.ContactFullName = req.ContactFullName?.Trim();
            task.Company.ContactRole = req.ContactRole?.Trim();
            task.Company.ContactPhone = req.ContactPhone?.Trim();

            await _context.SaveChangesAsync();
            return Ok(new
            {
                companyName = task.Company.Name, website = task.Company.Website, sector = task.Company.Sector,
                subSector = task.Company.SubSector, employees = task.Company.Employees, revenue = task.Company.Revenue,
                purpose = task.Company.Purpose, reportEmail = task.Company.ReportEmail,
                contactFullName = task.Company.ContactFullName, contactRole = task.Company.ContactRole, contactPhone = task.Company.ContactPhone,
            });
        }
    }
}
