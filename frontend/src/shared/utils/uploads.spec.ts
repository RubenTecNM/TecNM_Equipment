import { describe, test } from 'node:test'
import assert from 'node:assert/strict'
import { findSaved, isUncertain } from './uploads.ts'

describe('subida sin respuesta', () => {
  test('solo la red caída o el proxy sin API dejan duda', () => {
    assert.deepEqual([0, 502, 503, 504].map(isUncertain), [true, true, true, true])
    assert.deepEqual([400, 403, 409, 413, 429, 500].map(isUncertain), [false, false, false, false, false, false])
  })

  test('reconoce el archivo recién guardado y no uno anterior, ajeno o distinto', () => {
    const doc = { documentId: 9, sizeBytes: 100, mimeType: 'application/pdf', createdBy: 5 }
    const file = { size: 100, type: 'application/pdf' }
    assert.equal(findSaved(new Set([1]), [doc], file, 5), doc)
    assert.equal(findSaved(new Set([9]), [doc], file, 5), undefined)
    assert.equal(findSaved(new Set(), [{ ...doc, createdBy: 6 }], file, 5), undefined)
    assert.equal(findSaved(new Set(), [{ ...doc, sizeBytes: 101 }], file, 5), undefined)
  })
})
