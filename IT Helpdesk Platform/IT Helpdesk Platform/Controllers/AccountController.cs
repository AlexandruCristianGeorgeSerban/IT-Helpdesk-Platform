using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace IT_Helpdesk_Platform.Controllers
{
    public class AccountController : Controller
    {
        private readonly SignInManager<User> _signInManager;
        private readonly UserManager<User> _userManager;
        private readonly IDepartmentService _departmentService;
        private readonly IAuthService _authService;
        private readonly ILogger<AccountController> _logger;

        public AccountController(
            SignInManager<User> signInManager,
            UserManager<User> userManager,
            IDepartmentService departmentService,
            IAuthService authService,
            ILogger<AccountController> logger)
        {
            _signInManager = signInManager;
            _userManager = userManager;
            _departmentService = departmentService;
            _authService = authService;
            _logger = logger;
        }

        [HttpGet]
        public IActionResult Login()
        {
            ViewBag.Departments = new SelectList(_departmentService.GetAllDepartments(), "Id", "Name");
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (ModelState.IsValid)
            {
                var result = await _signInManager.PasswordSignInAsync(model.Email!, model.Password!, model.RememberMe, lockoutOnFailure: true);

                if (result.Succeeded)
                {
                    var user = await _userManager.FindByEmailAsync(model.Email!);
                    if (user?.Role == "Admin") return RedirectToAction("AdministratorDashboard", "Home");
                    if (user?.Role == "Agent") return RedirectToAction("AgentDashboard", "Home");
                    return RedirectToAction("UserDashboard", "Home");
                }

                if (result.IsLockedOut)
                {
                    ModelState.AddModelError(string.Empty, "Your account has been temporarily locked due to too many failed attempts. Please try again later.");
                }
                else
                {
                    // Uniform error message to prevent account/email enumeration
                    ModelState.AddModelError(string.Empty, "Invalid email or password.");
                }
            }

            ViewBag.Departments = new SelectList(_departmentService.GetAllDepartments(), "Id", "Name");
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            await _signInManager.SignOutAsync();
            return RedirectToAction("GuestDashboard", "Home");
        }

        [Authorize]
        [HttpGet]
        public async Task<IActionResult> Profile()
        {
            if (User.Identity?.Name == null) return RedirectToAction("Login");

            var user = await _authService.GetUserProfileWithDetailsAsync(User.Identity.Name);
            if (user == null)
            {
                await _signInManager.SignOutAsync();
                return RedirectToAction("Login");
            }

            return View(user);
        }

        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateProfile(string FirstName, string LastName, string PhoneNumber, bool EmailNotificationsEnabled, bool PushNotificationsEnabled, IFormFile? ProfilePicture)
        {
            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return Challenge();

            var (success, errorMessage) = await _authService.UpdateProfileAsync(currentUser.Id, FirstName, LastName, PhoneNumber, EmailNotificationsEnabled, PushNotificationsEnabled, ProfilePicture);

            if (success)
                TempData["ProfileSuccess"] = "Profile successfully updated!";
            else
                TempData["ProfileError"] = errorMessage ?? "Could not update profile. Please check your input and try again.";

            return RedirectToAction("Profile");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RegisterAjax(string FirstName, string LastName, int DepartmentId, string Email, string Password, string ConfirmPassword)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(FirstName) || string.IsNullOrWhiteSpace(LastName) ||
                    string.IsNullOrWhiteSpace(Email) || string.IsNullOrWhiteSpace(Password) ||
                    string.IsNullOrWhiteSpace(ConfirmPassword))
                {
                    return Json(new { success = false, message = "All fields are required." });
                }

                if (Password != ConfirmPassword)
                    return Json(new { success = false, message = "Passwords do not match." });

                if (_departmentService.GetDepartmentById(DepartmentId) == null)
                    return Json(new { success = false, message = "Please select a valid department." });

                var (success, errors, user) = await _authService.RegisterUserAsync(FirstName.Trim(), LastName.Trim(), DepartmentId, Email.Trim(), Password);

                if (!success)
                    return Json(new { success = false, message = string.Join(" | ", errors) });

                await _signInManager.SignInAsync(user!, isPersistent: false);
                return Json(new { success = true, email = Email.Trim(), redirectUrl = "/Home/UserDashboard" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during AJAX registration for {Email}", Email);
                return Json(new { success = false, message = "An unexpected server error occurred while creating your account." });
            }
        }

        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyAccountManual([FromForm] string email)
        {
            if (string.IsNullOrEmpty(email)) return Json(new { success = false, message = "Email is missing!" });

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return Unauthorized();

            if (!string.Equals(currentUser.Email, email, StringComparison.OrdinalIgnoreCase) && !User.IsInRole("Admin"))
            {
                return Forbid();
            }

            bool success = await _authService.VerifyAccountAsync(email);
            if (!success) return Json(new { success = false, message = "User not found or verification failed." });

            return Json(new { success = true });
        }
    }
}
