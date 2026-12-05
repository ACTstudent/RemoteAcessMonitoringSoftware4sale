(() => {
    const CONTROL_CHAR_REGEX = /[\u0000-\u001F\u007F]/;
    const MULTILINE_CONTROL_REGEX = /[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]/;
    const USERNAME_REGEX = /^[A-Za-z0-9][A-Za-z0-9._@-]*$/;
    const STUDENT_NUMBER_REGEX = /^[A-Za-z0-9][A-Za-z0-9._-]*$/;
    const CONTACT_NUMBER_REGEX = /^[0-9+\-\s().]+$/;
    const STATION_NAME_REGEX = /^[A-Za-z0-9][A-Za-z0-9 ._-]*$/;
    const EMAIL_REGEX = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
    const DNS_LABEL_REGEX = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/i;

    function isPostForm(form) {
        return form instanceof HTMLFormElement &&
            (form.getAttribute("method") || "get").trim().toLowerCase() === "post";
    }

    function hasValidatableFields(form) {
        return Boolean(form.querySelector(
            "input:not([type='hidden']):not([type='submit']):not([type='button']):not([type='reset']):not([type='image']), select, textarea"
        ));
    }

    function disableNativeValidation(root) {
        const forms = root instanceof HTMLFormElement ? [root] : root.querySelectorAll("form");
        forms.forEach(form => {
            if (isPostForm(form) && hasValidatableFields(form)) {
                form.noValidate = true;
            }
        });
    }

    function isControlActive(el) {
        if (el.disabled) return false;
        if (el instanceof HTMLInputElement && ["hidden", "submit", "button", "reset", "image"].includes(el.type)) {
            return false;
        }
        const inactiveTab = el.closest(".tab-pane:not(.active)");
        if (inactiveTab) return false;
        if (el.offsetParent === null && getComputedStyle(el).position !== "fixed") {
            return false;
        }
        return true;
    }

    function getFieldLabel(el) {
        if (el.id) {
            const label = document.querySelector(`label[for='${CSS.escape(el.id)}']`);
            if (label) {
                const text = label.textContent
                    .replace(/\(optional\)/gi, "")
                    .replace(/\(leave blank[^)]*\)/gi, "")
                    .replace(/\*/g, "")
                    .trim();
                if (text) return text;
            }
        }
        const aria = el.getAttribute("aria-label");
        if (aria) {
            return aria.replace(/\(optional\)/gi, "").trim();
        }
        return "This field";
    }

    function isValidDomainPattern(raw) {
        let value = raw.trim();
        if (!value || /\s/.test(value)) return false;

        value = value.replace(/^https?:\/\//i, "");
        const slashIdx = value.search(/[/?#]/);
        if (slashIdx >= 0) {
            value = value.slice(0, slashIdx);
        }

        const colonIdx = value.indexOf(":");
        if (colonIdx >= 0) {
            const portPart = value.slice(colonIdx + 1);
            if (!/^\d{1,5}$/.test(portPart)) return false;
            const port = Number(portPart);
            if (port < 1 || port > 65535) return false;
            value = value.slice(0, colonIdx);
        }

        value = value.replace(/^\*\./, "").replace(/\.+$/, "");
        if (!value || value.length > 253) return false;
        if (value.toLowerCase() === "localhost") return true;

        const labels = value.split(".");
        if (labels.length < 2) return false;
        return labels.every(label => DNS_LABEL_REGEX.test(label));
    }

    function getFeedbackAnchor(el) {
        return el.closest(".password-field, .input-group") || el;
    }

    function clearFieldError(el) {
        el.classList.remove("is-invalid");
        el.removeAttribute("aria-invalid");
        const anchor = getFeedbackAnchor(el);
        const parent = anchor.parentElement;
        if (!parent) return;
        const next = anchor.nextElementSibling;
        if (next && next.hasAttribute("data-cams-feedback")) {
            next.remove();
        }
    }

    function clearFormErrors(container) {
        if (!container) return;
        container.querySelectorAll(".is-invalid").forEach(el => {
            el.classList.remove("is-invalid");
            el.removeAttribute("aria-invalid");
        });
        container.querySelectorAll("[data-cams-feedback]").forEach(el => el.remove());
    }

    function showFieldError(el, message) {
        el.classList.add("is-invalid");
        el.setAttribute("aria-invalid", "true");

        const anchor = getFeedbackAnchor(el);
        let feedback = anchor.nextElementSibling;
        if (!feedback || !feedback.hasAttribute("data-cams-feedback")) {
            feedback = document.createElement("div");
            feedback.className = "invalid-feedback d-block";
            feedback.setAttribute("data-cams-feedback", "true");
            anchor.insertAdjacentElement("afterend", feedback);
        }
        feedback.textContent = message;
    }

    function validateControl(el, form, forceRequired) {
        const raw = el.value ?? "";
        const trimmed = raw.trim();
        const label = getFieldLabel(el);
        const isPassword = el instanceof HTMLInputElement && el.type === "password";
        const isSelect = el instanceof HTMLSelectElement;
        const isTextarea = el instanceof HTMLTextAreaElement;
        const required = forceRequired || el.hasAttribute("required");

        if (required && trimmed.length === 0) {
            return isSelect ? `Please select ${label.toLowerCase()}.` : `${label} is required.`;
        }

        if (trimmed.length === 0) {
            return null;
        }

        const ctrlRegex = isTextarea ? MULTILINE_CONTROL_REGEX : CONTROL_CHAR_REGEX;
        if (ctrlRegex.test(trimmed)) {
            return `${label} contains invalid control characters.`;
        }

        const minLengthAttr = el.getAttribute("minlength");
        if (minLengthAttr !== null) {
            const minLength = Number(minLengthAttr);
            if (Number.isFinite(minLength) && minLength > 0 && trimmed.length < minLength) {
                if (isPassword && minLength >= 12) {
                    return "Administrator password must be at least 12 characters.";
                }
                if (isPassword) {
                    return `Password must be at least ${minLength} characters.`;
                }
                return `${label} must be at least ${minLength} characters.`;
            }
        }

        const maxLengthAttr = el.getAttribute("maxlength");
        if (maxLengthAttr !== null) {
            const maxLength = Number(maxLengthAttr);
            if (Number.isFinite(maxLength) && maxLength > 0 && trimmed.length > maxLength) {
                return `${label} cannot exceed ${maxLength} characters.`;
            }
        }

        if (el instanceof HTMLInputElement && el.type === "number") {
            const num = Number(trimmed);
            if (!Number.isFinite(num)) {
                return `${label} must be a valid number.`;
            }
            const minAttr = el.getAttribute("min");
            const maxAttr = el.getAttribute("max");
            if (minAttr !== null && maxAttr !== null) {
                const min = Number(minAttr);
                const max = Number(maxAttr);
                if (num < min || num > max) {
                    return `${label} must be between ${min} and ${max}.`;
                }
            } else if (minAttr !== null && num < Number(minAttr)) {
                return `${label} must be at least ${minAttr}.`;
            } else if (maxAttr !== null && num > Number(maxAttr)) {
                return `${label} cannot exceed ${maxAttr}.`;
            }
        }

        if (el instanceof HTMLInputElement && el.type === "email") {
            if (/\s/.test(trimmed) || !EMAIL_REGEX.test(trimmed)) {
                return "Enter a valid email address, or leave it empty.";
            }
        }

        const name = el.getAttribute("name") || "";

        if (name === "ConfirmPassword") {
            const newPw = form.querySelector("input[name='NewPassword']");
            if (newPw && newPw.value.trim() !== trimmed) {
                return "New password and confirmation do not match.";
            }
        }

        if (name === "Username" || name === "username" || name === "bulkUserNames") {
            if (!USERNAME_REGEX.test(trimmed)) {
                return "Username must start with a letter or number and use only letters, numbers, ., _, -, or @ with no spaces.";
            }
            return null;
        }

        if (name === "StudentNumber") {
            if (!STUDENT_NUMBER_REGEX.test(trimmed)) {
                return "Student ID / LRN must start with a letter or number and use only letters, numbers, ., _, or - with no spaces.";
            }
            return null;
        }

        if (name === "ContactNumber") {
            if (!CONTACT_NUMBER_REGEX.test(trimmed) || !/\d/.test(trimmed)) {
                return "Contact number can contain only digits, spaces, +, -, parentheses, and dots.";
            }
            return null;
        }

        if (name === "LaboratoryStation") {
            if (!STATION_NAME_REGEX.test(trimmed)) {
                return "Station name must start with a letter or number and use only letters, numbers, spaces, ., _, or -.";
            }
            return null;
        }

        if (name === "Target" || name === "Value" || name === "Pattern" || name === "DomainPattern") {
            const typeSelect = form.querySelector("select[name='RuleType'], select[name='TargetType']");
            const targetType = name === "DomainPattern"
                ? "Website"
                : (typeSelect ? typeSelect.value.trim() : "");
            if (/^(Website|Domain)$/i.test(targetType)) {
                if (!isValidDomainPattern(trimmed)) {
                    return `${label} must be a valid domain or wildcard pattern (for example, example.com or *.example.com) with no spaces.`;
                }
            } else if (/[<>|"]/.test(trimmed)) {
                return `${label} contains invalid path characters (<, >, |, or ").`;
            }
            return null;
        }

        const pattern = el.getAttribute("pattern");
        if (pattern) {
            try {
                const regex = new RegExp(`^(?:${pattern})$`, "u");
                if (!regex.test(trimmed)) {
                    return el.getAttribute("title") || `${label} format is invalid.`;
                }
            } catch {
                // Ignore invalid regex syntax so client UI never crashes.
            }
        }

        return null;
    }

    function validateBulkRows(form) {
        const rowInputs = Array.from(form.querySelectorAll("tbody tr")).filter(row => {
            if (!row.querySelector("input[name='bulkFirstNames']")) return false;
            const inactiveTab = row.closest(".tab-pane:not(.active)");
            return !inactiveTab && row.offsetParent !== null;
        });
        if (rowInputs.length === 0) return [];

        const errors = [];
        let anyFilledRow = false;

        rowInputs.forEach(row => {
            const first = row.querySelector("input[name='bulkFirstNames']");
            const last = row.querySelector("input[name='bulkLastNames']");
            const user = row.querySelector("input[name='bulkUserNames']");
            const pass = row.querySelector("input[name='bulkPasswords']");
            const fields = [first, last, user, pass].filter(Boolean);
            const hasAny = fields.some(f => (f.value || "").trim().length > 0);
            if (!hasAny) return;
            anyFilledRow = true;

            [
                [first, true],
                [last, true],
                [user, false],
                [pass, true]
            ].forEach(([field, required]) => {
                if (!field) return;
                const msg = validateControl(field, form, required);
                if (msg) errors.push({ el: field, message: msg });
            });
        });

        if (!anyFilledRow) {
            const firstRow = rowInputs[0];
            ["bulkFirstNames", "bulkLastNames", "bulkPasswords"].forEach(name => {
                const field = firstRow.querySelector(`input[name='${name}']`);
                if (field) {
                    errors.push({ el: field, message: `${getFieldLabel(field)} is required.` });
                }
            });
        }

        return errors;
    }

    function validateForm(form) {
        clearFormErrors(form);

        const bulkErrorList = validateBulkRows(form);
        const handledBulkElements = new Set(
            Array.from(form.querySelectorAll("input[name='bulkFirstNames'], input[name='bulkLastNames'], input[name='bulkUserNames'], input[name='bulkPasswords']"))
        );

        const errors = [...bulkErrorList];
        const controls = form.querySelectorAll("input, select, textarea");

        controls.forEach(el => {
            if (handledBulkElements.has(el)) return;
            if (!isControlActive(el)) return;
            const msg = validateControl(el, form, false);
            if (msg) {
                errors.push({ el, message: msg });
            }
        });

        errors.forEach(({ el, message }) => showFieldError(el, message));

        if (errors.length > 0) {
            errors[0].el.focus();
            return false;
        }
        return true;
    }

    disableNativeValidation(document);

    document.addEventListener("focusin", event => {
        const target = event.target;
        if (target instanceof HTMLElement && target.form) {
            disableNativeValidation(target.form);
        }
    });

    document.addEventListener("submit", event => {
        const form = event.target;
        if (!isPostForm(form) || !hasValidatableFields(form)) return;
        disableNativeValidation(form);

        if (!validateForm(form)) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }, true);

    document.addEventListener("input", event => {
        const target = event.target;
        if (target instanceof HTMLElement && target.classList.contains("is-invalid")) {
            clearFieldError(target);
        }
    });

    document.addEventListener("change", event => {
        const target = event.target;
        if (target instanceof HTMLElement && target.classList.contains("is-invalid")) {
            clearFieldError(target);
        }
    });

    document.addEventListener("hidden.bs.modal", event => {
        if (event.target instanceof HTMLElement) {
            clearFormErrors(event.target);
        }
    });
})();
