using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using IT_Helpdesk_Platform.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace IT_Helpdesk_Platform.Services
{
    public class AuthService : IAuthService
    {
        private static readonly HashSet<string> AllowedAvatarExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp"
        };
        private const long MaxAvatarSizeBytes = 5 * 1024 * 1024; // 5 MB

        private readonly UserManager<User> _userManager;
        private readonly IRepositoryWrapper _wrapper;
        private readonly IdentityOptions _identityOptions;
        private readonly IWebHostEnvironment _env;

        public AuthService(UserManager<User> userManager, IRepositoryWrapper wrapper, IOptions<IdentityOptions> identityOptions, IWebHostEnvironment env)
        {
            _userManager = userManager;
            _wrapper = wrapper;
            _identityOptions = identityOptions.Value;
            _env = env;
        }

        public async Task<int?> GetLockoutMinutesLeftAsync(string email)
        {
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null) return null;

            var lockoutEnd = await _userManager.GetLockoutEndDateAsync(user);
            if (lockoutEnd.HasValue)
            {
                var timeLeft = lockoutEnd.Value - DateTimeOffset.UtcNow;
                return (int)Math.Ceiling(timeLeft.TotalMinutes);
            }
            return null;
        }

        public async Task<int?> GetAttemptsLeftAsync(string email)
        {
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null) return null;

            int failedCount = await _userManager.GetAccessFailedCountAsync(user);
            int maxAttempts = _identityOptions.Lockout.MaxFailedAccessAttempts;

            return maxAttempts - failedCount;
        }

        public async Task<User?> GetUserProfileWithDetailsAsync(string email)
        {
            return await _wrapper.User.GetUserWithProfileDetailsAsync(email);
        }

        public async Task<(bool Success, string? ErrorMessage)> UpdateProfileAsync(int id, string firstName, string lastName, string phoneNumber, bool emailNotifications, bool pushNotifications, IFormFile? profilePicture)
        {
            if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName))
                return (false, "First name and last name are required.");

            var user = await _userManager.FindByIdAsync(id.ToString());
            if (user == null) return (false, "User account not found.");

            user.FirstName = firstName.Trim();
            user.LastName = lastName.Trim();
            user.PhoneNumber = string.IsNullOrWhiteSpace(phoneNumber) ? null : phoneNumber.Trim();
            user.EmailNotificationsEnabled = emailNotifications;
            user.PushNotificationsEnabled = pushNotifications;

            if (profilePicture != null && profilePicture.Length > 0)
            {
                if (profilePicture.Length > MaxAvatarSizeBytes)
                    return (false, "Profile picture exceeds the maximum allowed size of 5 MB.");

                var ext = Path.GetExtension(profilePicture.FileName);
                if (string.IsNullOrWhiteSpace(ext) || !AllowedAvatarExtensions.Contains(ext))
                    return (false, "Unsupported image format. Allowed formats: JPG, JPEG, PNG, WEBP.");

                var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");

                if (!string.IsNullOrEmpty(user.ProfilePicturePath) &&
                    !user.ProfilePicturePath.StartsWith("/images/", StringComparison.OrdinalIgnoreCase) &&
                    !user.ProfilePicturePath.StartsWith("/uploads/avatars/default_", StringComparison.OrdinalIgnoreCase))
                {
                    string oldFilePath = Path.Combine(webRoot, user.ProfilePicturePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(oldFilePath)) File.Delete(oldFilePath);
                }

                string uploadFolder = Path.Combine(webRoot, "uploads", "avatars");
                if (!Directory.Exists(uploadFolder)) Directory.CreateDirectory(uploadFolder);

                string uniqueFileName = $"{Guid.NewGuid()}_{Path.GetFileName(profilePicture.FileName)}";
                string filePath = Path.Combine(uploadFolder, uniqueFileName);

                using (var fileStream = new FileStream(filePath, FileMode.Create))
                {
                    await profilePicture.CopyToAsync(fileStream);
                }

                user.ProfilePicturePath = "/uploads/avatars/" + uniqueFileName;
            }

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return (false, string.Join(" ", result.Errors.Select(e => e.Description)));

            return (true, null);
        }

        public async Task<(bool Success, string[] Errors, User? User)> RegisterUserAsync(string firstName, string lastName, int departmentId, string email, string password)
        {
            var newUser = new User
            {
                UserName = email,
                Email = email,
                FirstName = firstName,
                LastName = lastName,
                DepartmentId = departmentId,
                Role = "User",
                EmailConfirmed = true
            };

            var result = await _userManager.CreateAsync(newUser, password);

            if (!result.Succeeded)
            {
                var errors = result.Errors.Select(e => e.Description).ToArray();
                return (false, errors, null);
            }

            await _userManager.AddToRoleAsync(newUser, "User");
            return (true, Array.Empty<string>(), newUser);
        }

        public async Task<bool> VerifyAccountAsync(string email)
        {
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null) return false;

            user.EmailConfirmed = true;
            var result = await _userManager.UpdateAsync(user);
            return result.Succeeded;
        }
    }
}