import { describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { renderWithProviders, testQueryClient } from '@/test/render'
import { useByIds } from './useByIds'

interface Named {
  id: string
  name: string
}

/** Answers for every id but the hidden one, as the server does for a title an account may not see. */
const read = vi.fn((ids: readonly string[]) =>
  Promise.resolve(ids.filter((id) => id !== 'hidden').map((id): Named => ({ id, name: `Name of ${id}` }))),
)

function Names({ ids }: { ids: readonly string[] }) {
  const rows = useByIds<Named>(['things'], ids, read)
  return (
    <ul>
      {ids.map((id, index) => (
        <li key={index}>{rows.find(id)?.name ?? (rows.isLoading ? 'on its way' : 'not found')}</li>
      ))}
    </ul>
  )
}

const shown = () => screen.getAllByRole('listitem').map((item) => item.textContent)

describe('useByIds', () => {
  it('asks once for each id, a bounded number at a time, whatever order they come in', async () => {
    const ids = Array.from({ length: 130 }, (_, i) => `id-${i}`)
    renderWithProviders(<Names ids={[...ids, 'id-0'].reverse()} />)

    await waitFor(() => expect(shown()).not.toContain('on its way'))

    const asked = read.mock.calls.map(([chunk]) => chunk)
    expect(asked.map((chunk) => chunk.length)).toEqual([60, 60, 10])
    expect([...asked.flat()].sort()).toEqual([...ids].sort())
    expect(shown()).toHaveLength(131)
  })

  it('does not tell a hidden row from one that does not exist', async () => {
    renderWithProviders(<Names ids={['a', 'hidden']} />)

    await waitFor(() => expect(shown()).toEqual(['Name of a', 'not found']))
  })

  it('asks nothing when there is nothing to name', () => {
    renderWithProviders(<Names ids={[]} />)

    expect(read).not.toHaveBeenCalled()
  })

  it('keeps the rows it has while it asks about another', async () => {
    const client = testQueryClient()
    const { rerender } = renderWithProviders(<Names ids={['b']} />, client)
    await waitFor(() => expect(shown()).toEqual(['Name of b']))

    read.mockImplementationOnce(() => new Promise(() => {}))
    rerender(<Names ids={['a', 'b']} />)

    expect(shown()).toEqual(['on its way', 'Name of b'])
  })

  it('shows nothing of what another account read before the cache was cleared', async () => {
    const client = testQueryClient()
    const { unmount } = renderWithProviders(<Names ids={['a']} />, client)
    await waitFor(() => expect(shown()).toEqual(['Name of a']))
    unmount()
    client.clear() // what a change of session does

    read.mockResolvedValueOnce([])
    renderWithProviders(<Names ids={['a', 'b']} />, client)

    expect(shown()).toEqual(['on its way', 'on its way'])
    await waitFor(() => expect(shown()).toEqual(['not found', 'not found']))
  })

  it('reads again when its key is made stale, and forgets what is no longer answered', async () => {
    const client = testQueryClient()
    renderWithProviders(<Names ids={['a']} />, client)
    await waitFor(() => expect(shown()).toEqual(['Name of a']))

    read.mockResolvedValueOnce([])
    await client.invalidateQueries({ queryKey: ['things'] })

    await waitFor(() => expect(shown()).toEqual(['not found']))
  })
})
