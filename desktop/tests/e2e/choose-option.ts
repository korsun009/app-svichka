import type { Locator, Page } from '@playwright/test'

export async function chooseOption(page: Page, combobox: Locator, value: string) {
  await combobox.click()
  await page.getByRole('listbox').locator('[role="option"][data-value="' + value + '"]').click()
}
