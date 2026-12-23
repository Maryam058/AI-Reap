import type { Page } from '@playwright/test';
import { test, expect } from '../support/realGuard';
import { unexpectedApiWrites } from '../support/realAuth';

/**
 * REAL registration-page tests (replace register.mocked.spec.ts R1-R9) against the running frontend.
 * No account is ever created: POST /api/auth/register never reaches the API. The guard treats one as an
 * unexpected write and stops the test, except in R5, where holdBackRegister() aborts it in the browser to
 * prove that a valid form is submitted.
 *
 * Not converted (still in register.mocked.spec.ts), because each one sends a real registration:
 *  - R10 password-rule 400, R11 duplicate-email 400, R13 pending state: the request reaches the shared
 *    AIReapDb. Identity rejects these before inserting, but they need explicit approval first.
 *  - R12 network failure: a dropped connection cannot be produced for real without stopping the API.
 *  - R14 successful sign-up: creates a user; needs an isolated test database.
 * The values below are placeholders for addresses that do not exist.
 */

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const NAME = 'Placeholder Register';
const EMAIL = 'e2e.no-account.register@example.invalid';
const PASSWORD = 'Placeholder-Pass-1!';

function registerForm(page: Page) {
  const field = (label: string) => page.locator('.field').filter({ has: page.getByLabel(label, { exact: true }) });
  return {
    heading: page.getByRole('heading', { name: 'Create your account' }),
    fullName: page.getByLabel('Full name', { exact: true }),
    email: page.getByLabel('Work email', { exact: true }),
    password: page.getByLabel('Password', { exact: true }),
    confirm: page.getByLabel('Confirm password', { exact: true }),
    passwordToggle: field('Password').getByRole('button'),
    confirmToggle: field('Confirm password').getByRole('button'),
    submit: page.getByRole('button', { name: 'Create account' }),
    serverError: page.locator('.alert.alert-danger'),
    signInLink: page.getByRole('link', { name: 'Sign in' }),
  };
}

async function openRegister(page: Page) {
  await page.goto('/register');
  await expect(registerForm(page).heading).toBeVisible();
}

async function fillValidForm(page: Page) {
  const f = registerForm(page);
  await f.fullName.fill(NAME);
  await f.email.fill(EMAIL);
  await f.password.fill(PASSWORD);
  await f.confirm.fill(PASSWORD);
}

test.describe('Registration page (real frontend, no sign-up sent)', () => {
  test.afterEach(async ({ realGuard }) => {
    expect(unexpectedApiWrites(realGuard.apiRequests), 'no write reached the API').toEqual([]);
    expect(realGuard.loginRequests(), 'no login either').toBe(0);
  });

  test('R1. shows heading, four fields, password hint, role note and submit button', async ({ page, realGuard }) => {
    await openRegister(page);
    const f = registerForm(page);
    await expect(f.fullName).toBeVisible();
    await expect(f.email).toHaveAttribute('type', 'email');
    await expect(f.password).toHaveAttribute('type', 'password');
    await expect(f.confirm).toHaveAttribute('type', 'password');
    await expect(page.getByText('At least 8 characters.')).toBeVisible();
    await expect(page.getByText(/New accounts have no access until an administrator assigns you a role/)).toBeVisible();
    await expect(f.submit).toBeEnabled();
    await expect(f.signInLink).toBeVisible();
    expect(realGuard.apiRequests, 'the sign-up page calls no API').toEqual([]);
  });

  test('R2. empty submit shows all four required errors and sends no request', async ({ page, realGuard }) => {
    await openRegister(page);
    const f = registerForm(page);
    await f.submit.click();
    await expect(page.getByText('Full name is required.')).toBeVisible();
    await expect(page.getByText('Work email is required.')).toBeVisible();
    await expect(page.getByText('Password is required.')).toBeVisible();
    await expect(page.getByText('Confirm your password.')).toBeVisible();
    for (const input of [f.fullName, f.email, f.password, f.confirm]) {
      await expect(input).toHaveAttribute('aria-invalid', 'true');
    }
    await expect(page.getByText('At least 8 characters.')).toHaveCount(0);
    expect(realGuard.heldBackRegisters()).toBe(0);
    await expect(page).toHaveURL(/\/register$/);
  });

  test('R3. whitespace-only full name counts as empty', async ({ page }) => {
    await openRegister(page);
    await fillValidForm(page);
    await registerForm(page).fullName.fill('   ');
    await registerForm(page).submit.click();
    await expect(page.getByText('Full name is required.')).toBeVisible();
  });

  test('R4. invalid email formats are rejected', async ({ page }) => {
    await openRegister(page);
    const f = registerForm(page);
    await fillValidForm(page);
    for (const bad of ['not-an-email', 'user@nodot', 'user @example.com', '@example.com']) {
      await f.email.fill(bad);
      await f.submit.click();
      await expect(page.getByText('Enter a valid email address.'), `email "${bad}"`).toBeVisible();
    }
  });

  test('R5. password shorter than 8 characters is rejected; exactly 8 passes and the form submits', async ({ page, realGuard }) => {
    realGuard.holdBackRegister();
    await openRegister(page);
    const f = registerForm(page);
    await fillValidForm(page);

    await f.password.fill('Abc12!x');
    await f.confirm.fill('Abc12!x');
    await f.submit.click();
    await expect(page.getByText('Use at least 8 characters.')).toBeVisible();
    await expect(page.getByText('At least 8 characters.', { exact: true })).toHaveCount(0);
    expect(realGuard.heldBackRegisters()).toBe(0);

    // Boundary: 8 characters pass the client check, so the page sends the sign-up. The guard aborts it in
    // the browser (it never reaches the API) and the page shows its network-failure message.
    await f.password.fill('Abc12!xy');
    await f.confirm.fill('Abc12!xy');
    await f.submit.click();
    await expect(f.serverError).toHaveText('Registration failed. Please try again.');
    await expect(page.getByText('Use at least 8 characters.')).toHaveCount(0);
    expect(realGuard.heldBackRegisters(), 'one sign-up attempted, held back before the API').toBe(1);
  });

  test('R6. mismatched confirmation shows "Passwords do not match." and sends no request', async ({ page, realGuard }) => {
    await openRegister(page);
    const f = registerForm(page);
    await fillValidForm(page);
    await f.confirm.fill(`${PASSWORD}-different`);
    await f.submit.click();
    await expect(page.getByText('Passwords do not match.')).toBeVisible();
    await expect(f.confirm).toHaveAttribute('aria-invalid', 'true');
    await expect(f.password).not.toHaveAttribute('aria-invalid', 'true');
    expect(realGuard.heldBackRegisters()).toBe(0);
  });

  test('R7. typing in a field clears only that field error', async ({ page }) => {
    await openRegister(page);
    const f = registerForm(page);
    await f.submit.click();
    const steps: [typeof f.fullName, string][] = [
      [f.fullName, 'Full name is required.'],
      [f.email, 'Work email is required.'],
      [f.password, 'Password is required.'],
      [f.confirm, 'Confirm your password.'],
    ];
    for (let i = 0; i < steps.length; i++) {
      const [input, message] = steps[i];
      await input.fill('a');
      await expect(page.getByText(message)).toHaveCount(0);
      for (const [, later] of steps.slice(i + 1)) {
        await expect(page.getByText(later)).toBeVisible();
      }
    }
  });

  test('R8. show/hide toggles each password field independently', async ({ page }) => {
    await openRegister(page);
    const f = registerForm(page);
    await f.password.fill(PASSWORD);
    await f.confirm.fill(PASSWORD);
    await expect(f.passwordToggle).toHaveAccessibleName('Show password');
    await f.passwordToggle.click();
    await expect(f.password).toHaveAttribute('type', 'text');
    await expect(f.confirm).toHaveAttribute('type', 'password');
    await expect(f.passwordToggle).toHaveAccessibleName('Hide password');
    await f.confirmToggle.click();
    await expect(f.confirm).toHaveAttribute('type', 'text');
    await f.passwordToggle.click();
    await f.confirmToggle.click();
    await expect(f.password).toHaveAttribute('type', 'password');
    await expect(f.confirm).toHaveAttribute('type', 'password');
  });

  test('R9. "Sign in" goes to /login and "Sign up" comes back to /register', async ({ page }) => {
    await openRegister(page);
    await registerForm(page).signInLink.click();
    await expect(page).toHaveURL(/\/login$/);
    await expect(page.getByRole('heading', { name: 'Sign in to your account' })).toBeVisible();
    await page.getByRole('link', { name: 'Sign up' }).click();
    await expect(page).toHaveURL(/\/register$/);
    await expect(registerForm(page).heading).toBeVisible();
  });
});
