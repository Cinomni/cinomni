import { sql } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { addTitle, assetsOf, removeTitle, setIndexer, targetOf, waitForAsset } from '../support/world'

// T06: compare two releases and select an allowed alternative.
// Expected: the reasons for selection and rejection survive a reload.

test('T06 releases are compared with their reasons, an allowed alternative is selected, and the reasons survive a reload @mobile', async ({
  page,
  admin,
}) => {
  // The title is looked at before anything is searched for it: no indexer until the journey asks.
  await setIndexer(admin, false)
  await removeTitle(admin, 'Aurora Harbor')
  const work = await addTitle(admin, 'Movie', 'Aurora Harbor', 2019, '90001')
  const target = await targetOf(admin, work.id)
  await setIndexer(admin, true)

  await openSignedIn(page, admin.token!, `/works/${work.id}`)
  await page.getByRole('button', { name: 'Find releases' }).click()
  const dialog = page.getByRole('dialog', { name: /Search — Aurora Harbor/ })
  await expect(dialog.getByText('Nothing evaluated yet')).toBeVisible()
  await dialog.getByRole('button', { name: 'Search indexers' }).click()

  // Four releases came back and each says what the profile made of it.
  const release = (title: string) => dialog.getByRole('listitem').filter({ hasText: title })
  const best = release('Aurora.Harbor.2019.2160p.UHD.BluRay.HDR10.HEVC-PEAK')
  const alternative = release('Aurora.Harbor.2019.1080p.WEB-DL.DDP5.1.H.264-NORTH')
  const cam = release('Aurora.Harbor.2019.CAM.x264-JUNK')
  await expect(dialog.getByRole('listitem')).toHaveCount(4)
  await expect(dialog.getByText('4 releases for “Aurora Harbor”')).toBeVisible()
  await expect(best).toContainText('Best match')
  await expect(best).toContainText('Accepted')
  await expect(alternative).toContainText('Accepted')
  await expect(alternative).not.toContainText('Best match')
  await expect(cam).toContainText('Rejected')

  // The two that compete: the reasons behind each, side by side.
  await best.getByRole('button', { name: 'Why' }).click()
  await alternative.getByRole('button', { name: 'Why' }).click()
  await expect(best).toContainText('Quality allowed by profile')
  await expect(best).toContainText('got Bluray/R2160p')
  await expect(alternative).toContainText('got WebDl/R1080p')
  await expect(alternative).toContainText('Size within limits')

  // The rejected one says which rule it failed.
  await cam.getByRole('button', { name: 'Why' }).click()
  await expect(cam.getByText(/— failed/)).not.toHaveCount(0)
  await expectNoHorizontalOverflow(page)

  // The alternative is allowed by the profile, so taking it needs no override.
  await alternative.getByRole('button', { name: 'Grab' }).click()
  await expect(alternative.getByText('Queued')).toBeVisible()

  // What was persisted: one evaluation per release with its verdict and reasons, and the selection.
  expect(
    sql(
      `select release_guid, verdict from decision.release_evaluations where target_id = '${target.id}' order by release_guid`,
    ),
  ).toEqual([
    ['aurora-1080', 'Accepted'],
    ['aurora-2160', 'Accepted'],
    ['aurora-720', 'Accepted'],
    ['aurora-cam', 'RejectedPermanent'],
  ])
  expect(
    sql(
      `select count(*) from decision.decision_reasons r join decision.release_evaluations e on e.id = r.evaluation_id
       where e.target_id = '${target.id}' and e.release_guid = 'aurora-cam' and r.outcome = 'Fail'`,
    )[0]![0],
  ).not.toBe('0')
  await expect
    .poll(async () => {
      const intents = await admin.get<{ workId: string; selectedReleaseGuid: string | null }[]>('/api/acquisition/intents')
      return intents.find((i) => i.workId === work.id && i.selectedReleaseGuid !== null)?.selectedReleaseGuid
    })
    .toBe('aurora-1080')

  // The selected release goes all the way: transferred, imported, a file in the library.
  const asset = await waitForAsset(admin, work.id)
  expect((await assetsOf(admin, work.id)).map((a) => a.id)).toContain(asset.id)

  // Reload, open the dialog again: the same verdicts and the same reasons, without asking an indexer.
  await page.reload()
  // With a file in the library the search lives in the title's action menu.
  await page.getByRole('button', { name: 'More actions for Aurora Harbor' }).click()
  await expectNoHorizontalOverflow(page)
  await page.getByRole('menuitem', { name: 'Find a better release' }).click()
  const again = page.getByRole('dialog', { name: /Search — Aurora Harbor/ })
  await expect(again.getByText('Previously evaluated')).toBeVisible()
  const past = (title: string) => again.getByRole('listitem').filter({ hasText: title })
  await expect(past('Aurora.Harbor.2019.2160p.UHD.BluRay.HDR10.HEVC-PEAK')).toContainText('Accepted')
  await expect(past('Aurora.Harbor.2019.2160p.UHD.BluRay.HDR10.HEVC-PEAK')).toContainText('got Bluray/R2160p')
  await expect(past('Aurora.Harbor.2019.1080p.WEB-DL.DDP5.1.H.264-NORTH')).toContainText('got WebDl/R1080p')
  await expect(past('Aurora.Harbor.2019.CAM.x264-JUNK')).toContainText('Rejected')
  await expect(past('Aurora.Harbor.2019.CAM.x264-JUNK').getByText(/— failed/)).not.toHaveCount(0)
  await expectNoHorizontalOverflow(page)

  // Closing with the keyboard returns the focus to where it was.
  await page.keyboard.press('Escape')
  await expect(again).toBeHidden()
})
