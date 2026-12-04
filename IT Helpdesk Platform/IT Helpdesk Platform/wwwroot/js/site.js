/* IT Helpdesk Platform */

// 1. Password Visibility Toggle
// Allows users to reveal or hide their password in input fields
function togglePassword(inputId, iconId) {
    const input = document.getElementById(inputId);
    const icon = document.getElementById(iconId);

    if (input && icon) {
        if (input.type === "password") {
            input.type = "text";
            icon.classList.remove("bi-eye");
            icon.classList.add("bi-eye-slash");
        } else {
            input.type = "password";
            icon.classList.remove("bi-eye-slash");
            icon.classList.add("bi-eye");
        }
    }
}

// DOM Initialization - Runs when the HTML is fully loaded
document.addEventListener("DOMContentLoaded", function () {

    // 2. Bootstrap Toasts Initialization
    // Automatically finds and displays any success/error popups (Toasts)
    var toastElList = [].slice.call(document.querySelectorAll('.toast'));
    var toastList = toastElList.map(function (toastEl) {
        return new bootstrap.Toast(toastEl, { delay: 3000 });
    });
    toastList.forEach(toast => toast.show());

    // 3. Back to Top Button Logic
    // Shows a button when scrolling down; clicking it scrolls smoothly to the top
    const backToTopBtn = document.getElementById("btnBackToTop");

    if (backToTopBtn) {
        // Show/hide the button based on vertical scroll position
        window.addEventListener("scroll", function () {
            if (window.scrollY > 300) {
                backToTopBtn.classList.add("show");
            } else {
                backToTopBtn.classList.remove("show");
            }
        });

        // Custom smooth scrolling animation logic
        backToTopBtn.addEventListener("click", function () {
            const targetPosition = 0;
            const startPosition = window.scrollY;
            const distance = targetPosition - startPosition;
            const duration = 500; // Animation duration in milliseconds
            let start = null;

            // Easing function for a natural slow-start, slow-end scroll feel
            function easeInOutQuad(t, b, c, d) {
                t /= d / 2;
                if (t < 1) return c / 2 * t * t + b;
                t--;
                return -c / 2 * (t * (t - 2) - 1) + b;
            }

            // Animation loop
            function animation(currentTime) {
                if (start === null) start = currentTime;
                const timeElapsed = currentTime - start;
                const run = easeInOutQuad(timeElapsed, startPosition, distance, duration);

                window.scrollTo(0, run);

                if (timeElapsed < duration) {
                    requestAnimationFrame(animation);
                } else {
                    window.scrollTo(0, 0); // Ensure it stops exactly at the top
                }
            }

            requestAnimationFrame(animation);
        });
    }

    // 4. Dark Mode Theme Toggle
    // Handles switching between light and dark themes and saves user preference
    const toggleBtn = document.getElementById('darkModeToggle');
    const themeIcon = document.getElementById('themeIcon');

    // Check if the user has a saved preference; otherwise, default to 'dark'
    const currentTheme = localStorage.getItem('theme') || 'dark';

    // Apply the initial theme on page load
    document.documentElement.setAttribute('data-bs-theme', currentTheme);
    updateIcon(currentTheme);

    // Listen for clicks on the dark mode toggle button
    if (toggleBtn) {
        toggleBtn.addEventListener('click', function () {
            const current = document.documentElement.getAttribute('data-bs-theme');
            const newTheme = current === 'dark' ? 'light' : 'dark';

            // Apply the new theme and save it to the browser's localStorage
            document.documentElement.setAttribute('data-bs-theme', newTheme);
            localStorage.setItem('theme', newTheme);
            updateIcon(newTheme);
        });
    }

    // Helper function to swap the sun/moon icon based on the active theme
    function updateIcon(theme) {
        if (!themeIcon) return;

        if (theme === 'dark') {
            themeIcon.classList.remove('bi-moon-fill');
            themeIcon.classList.add('bi-sun-fill', 'text-warning'); // Yellow sun
        } else {
            themeIcon.classList.remove('bi-sun-fill', 'text-warning');
            themeIcon.classList.add('bi-moon-fill'); // Standard moon
        }
    }

});

/**
 * 5. Updates the hidden input field by combining the country code and the phone digits.
 * This runs every time the user types a digit or changes the dropdown.
 */
function updateHiddenPhone() {
    let prefix = document.getElementById('countryCode').value;
    let digits = document.getElementById('phoneDigits').value.trim();
    
    // Combine them (e.g., "+40 777123456")
    if (digits.length > 0) {
        document.getElementById('fullPhoneNumber').value = prefix + ' ' + digits;
    } else {
        document.getElementById('fullPhoneNumber').value = '';
    }
}

/**
 * On page load, split the database phone number (e.g., "+40 774877546") 
 * so the dropdown and the input field show the correct values.
 */
document.addEventListener("DOMContentLoaded", function() {
    let fullPhoneInput = document.getElementById('fullPhoneNumber');
    
    if (fullPhoneInput && fullPhoneInput.value) {
        let fullPhone = fullPhoneInput.value;
        let spaceIndex = fullPhone.indexOf(' '); // Find where the prefix ends
        
        if (spaceIndex !== -1) {
            // Split by the first space
            let prefix = fullPhone.substring(0, spaceIndex);
            let digits = fullPhone.substring(spaceIndex + 1);
            
            // Set the UI elements
            document.getElementById('countryCode').value = prefix;
            document.getElementById('phoneDigits').value = digits;
        } else {
            // Fallback if there is no space saved in the database
            document.getElementById('phoneDigits').value = fullPhone;
        }
    }
});

function verifyAccountSimulated(email, redirectUrl, $btn, $errorDiv) {
    // Show a "verifying" state
    $btn.prop('disabled', true).html('<span class="spinner-border spinner-border-sm"></span> Verifying...');

    const tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
    const payload = { email: email };
    if (tokenInput) {
        payload.__RequestVerificationToken = tokenInput.value;
    }

    $.post('/Account/VerifyAccountManual', payload, function (res) {
        if (res.success) {
            // Update the UI to show the final success state
            $errorDiv.removeClass('alert-warning').addClass('alert-success')
                .html('<i class="bi bi-shield-check text-success" style="font-size: 3rem;"></i><br><br>Identity Verified!<br><small class="text-muted fs-6">Redirecting to your dashboard...</small>');

            $btn.fadeOut(500, function () {
                window.location.href = redirectUrl;
            });
        } else {
            $errorDiv.removeClass('alert-success').addClass('alert-danger').text('Verification failed. Please try again.');
            $btn.prop('disabled', false).text('Verify Account Now');
        }
    });
}

// 6. Real-Time SignalR Connection & Live Toast Notifications
window.helpdeskHubConnection = null;
window.helpdeskHubStartPromise = null;
window.currentTicketRoomId = null;
window.ticketViewCallbacks = null;
window._recentToastKeys = new Map();

window.showLiveToast = function (title, message, level, ticketId) {
    const dedupKey = `${ticketId || ''}|${title || ''}|${message || ''}`;
    const nowMs = Date.now();
    const lastShown = window._recentToastKeys.get(dedupKey);
    if (lastShown && (nowMs - lastShown) < 2500) {
        return false;
    }
    window._recentToastKeys.set(dedupKey, nowMs);

    const container = document.getElementById('liveToastContainer');
    if (!container || typeof bootstrap === 'undefined') return true;

    const headerColor = level === 'danger' ? 'bg-danger text-white'
        : (level === 'warning' ? 'bg-warning text-dark'
            : (level === 'success' ? 'bg-success text-white' : 'bg-primary text-white'));

    const toastEl = document.createElement('div');
    toastEl.className = 'toast border-0 shadow';
    toastEl.setAttribute('role', 'alert');
    toastEl.setAttribute('aria-live', 'assertive');
    toastEl.setAttribute('aria-atomic', 'true');

    const header = document.createElement('div');
    header.className = 'toast-header ' + headerColor;

    const icon = document.createElement('i');
    icon.className = 'bi bi-bell-fill me-2';
    const titleEl = document.createElement('strong');
    titleEl.className = 'me-auto';
    titleEl.textContent = title || 'Notification';
    const timeEl = document.createElement('small');
    timeEl.textContent = 'Just now';
    const closeBtn = document.createElement('button');
    closeBtn.type = 'button';
    closeBtn.className = level === 'warning' ? 'btn-close ms-2' : 'btn-close btn-close-white ms-2';
    closeBtn.setAttribute('data-bs-dismiss', 'toast');
    closeBtn.setAttribute('aria-label', 'Close');

    header.append(icon, titleEl, timeEl, closeBtn);

    const body = document.createElement('div');
    body.className = 'toast-body';
    const msgP = document.createElement('div');
    msgP.textContent = message || '';
    body.appendChild(msgP);

    if (ticketId) {
        const link = document.createElement('a');
        link.href = '/Tickets/ViewTicket/' + encodeURIComponent(ticketId);
        link.className = 'btn btn-sm btn-outline-primary mt-2';
        link.textContent = 'Open Ticket #' + ticketId;
        body.appendChild(link);
    }

    toastEl.append(header, body);
    container.appendChild(toastEl);

    const toast = new bootstrap.Toast(toastEl, { delay: 6000 });
    toastEl.addEventListener('hidden.bs.toast', function () { toastEl.remove(); });
    toast.show();
    return true;
};

window.joinTicketHubGroup = function (ticketId) {
    if (!ticketId) return;
    window.currentTicketRoomId = ticketId;
    const conn = window.helpdeskHubConnection;
    if (!conn || typeof signalR === 'undefined') return;

    if (conn.state === signalR.HubConnectionState.Connected) {
        conn.invoke('JoinTicketGroup', ticketId)
            .then(function () {
                if (window.ticketViewCallbacks && typeof window.ticketViewCallbacks.onSynced === 'function') {
                    window.ticketViewCallbacks.onSynced();
                }
            })
            .catch(function (err) {
                console.warn('JoinTicketGroup failed:', err);
            });
    }
};

window.registerTicketViewCallbacks = function (callbacks) {
    window.ticketViewCallbacks = callbacks;
    if (callbacks && callbacks.ticketId) {
        window.joinTicketHubGroup(callbacks.ticketId);
    }
};

document.addEventListener('DOMContentLoaded', function () {
    const container = document.getElementById('liveToastContainer');
    if (!container || typeof signalR === 'undefined') return;

    const conn = new signalR.HubConnectionBuilder()
        .withUrl('/ticketHub')
        .withAutomaticReconnect([0, 1000, 3000, 5000, 10000])
        .build();

    conn.on('ReceiveToastNotification', function (n) {
        if (!n) return;
        const shown = window.showLiveToast(n.title, n.message, n.level, n.ticketId);
        if (shown && typeof window.onLiveAgentNotification === 'function') {
            window.onLiveAgentNotification(n);
        }
    });

    conn.on('ReceiveComment', function (res) {
        if (window.ticketViewCallbacks && typeof window.ticketViewCallbacks.onComment === 'function') {
            window.ticketViewCallbacks.onComment(res);
        }
    });

    conn.on('ReceiveTicketUpdate', function (upd) {
        if (window.ticketViewCallbacks && typeof window.ticketViewCallbacks.onUpdate === 'function') {
            window.ticketViewCallbacks.onUpdate(upd);
        }
    });

    function startHubWithRetry() {
        window.helpdeskHubStartPromise = conn.start()
            .then(function () {
                if (typeof window.currentTicketRoomId === 'number' && window.currentTicketRoomId > 0) {
                    window.joinTicketHubGroup(window.currentTicketRoomId);
                }
            })
            .catch(function (err) {
                console.warn('SignalR connection error, retrying:', err);
                setTimeout(startHubWithRetry, 2000);
            });
    }

    conn.onreconnected(function () {
        if (typeof window.currentTicketRoomId === 'number' && window.currentTicketRoomId > 0) {
            window.joinTicketHubGroup(window.currentTicketRoomId);
        }
    });

    document.addEventListener('visibilitychange', function () {
        if (document.visibilityState === 'visible' && window.ticketViewCallbacks && typeof window.ticketViewCallbacks.onSynced === 'function') {
            window.ticketViewCallbacks.onSynced();
        }
    });

    window.helpdeskHubConnection = conn;
    startHubWithRetry();
});