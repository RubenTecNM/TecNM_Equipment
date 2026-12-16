// Tests del ticket guiado de Tecsito (node --test). Ejecutar desde frontend/: npm test
import { describe, test } from 'node:test'
import assert from 'node:assert/strict'
import { TECSITO_TAG, buildDraft, emptyAnswers, progressLabel, stepComplete, toCreatePayload, withEquipment } from './ticketWizard.ts'

const laptop = { assetId: 10, inventario: 'TEC-0010', tipo: 'Laptop', marca: 'Dell', modelo: 'Latitude 5420', serie: 'SN123', ubicacion: 'Lab de redes' }

function complete() {
  return {
    ...emptyAnswers(), categoryId: 3, categoryName: 'Equipo de cómputo', title: 'No prende',
    asset: laptop, locationId: 7, locationName: 'Lab de redes', priorityId: 2, priorityName: 'Normal', priorityCode: 'MEDIA',
  }
}

describe('ticket guiado', () => {
  test('muestra "Paso n de 4"', () => {
    assert.equal(progressLabel(1), 'Paso 1 de 4')
    assert.equal(progressLabel(4), 'Paso 4 de 4')
  })

  test('no hay borrador (ni ticket) hasta contestar qué pasa y la urgencia', () => {
    assert.equal(buildDraft(emptyAnswers()), null)
    assert.equal(buildDraft({ ...complete(), priorityId: null }), null)
    assert.equal(buildDraft({ ...complete(), title: '  ' }), null)
    assert.ok(buildDraft(complete()))
  })

  test('cada paso exige lo suyo', () => {
    assert.equal(stepComplete(1, { ...emptyAnswers(), title: 'x' }, false), false)
    assert.equal(stepComplete(1, { ...emptyAnswers(), title: 'x', categoryId: 1 }, false), true)
    assert.equal(stepComplete(2, emptyAnswers(), false), false)
    assert.equal(stepComplete(4, emptyAnswers(), true), false)
  })

  test('el ticket creado lleva marca, modelo, serie, inventario, tipo y ubicación del equipo registrado', () => {
    const body = toCreatePayload(buildDraft(complete())!)
    assert.equal(body.assetId, 10)
    assert.equal(body.locationId, 7)
    assert.equal(body.priorityId, 2)
    for (const text of ['Marca: Dell', 'Modelo: Latitude 5420', 'Número de serie: SN123', 'Número de inventario: TEC-0010', 'Tipo: Laptop', 'Ubicación del equipo: Lab de redes'])
      assert.ok(body.description.includes(text), text)
    assert.ok(body.description.endsWith(TECSITO_TAG))
  })

  test('otro equipo: solo marca y modelo que dijo la persona, sin activo ligado', () => {
    const draft = buildDraft({ ...complete(), asset: null, other: { brand: 'HP', model: '' } })!
    const body = toCreatePayload(draft)
    assert.equal(body.assetId, undefined)
    assert.ok(body.description.includes('Marca: HP'))
    assert.ok(body.description.includes('no está en el inventario'))
    assert.ok(!body.description.includes('Modelo'))
  })

  test('sin equipo: la descripción solo trae la marca de Tecsito', () => {
    assert.equal(toCreatePayload(buildDraft({ ...complete(), asset: null })!).description, TECSITO_TAG)
  })

  test('el título va en una sola línea (la API rechaza saltos de línea)', () => {
    assert.equal(toCreatePayload(buildDraft({ ...complete(), title: ' No prende\r\nni enciende\tel led ' })!).title, 'No prende ni enciende el led')
  })
})

describe('borrador del chat sin equipo', () => {
  const draft = { categoria_id: 1, categoria: 'Equipo', titulo: 'No prende', descripcion: 'Desde ayer', activo_id: null, equipo: null }
  const mine = { assetId: 10, inventoryCode: 'TEC-0010', assetTypeName: 'Laptop', manufacturerName: 'Dell', modelName: 'Latitude 5420', serialNumber: 'SN123', locationName: 'Lab de redes' }

  test('elegir uno de mis equipos lo liga y agrega sus datos a la descripción', () => {
    const d = withEquipment(draft, mine)
    assert.equal(d.activo_id, 10)
    assert.equal(d.equipo, 'TEC-0010')
    assert.match(d.descripcion!, /^Desde ayer\n\nDatos del equipo:\n- Tipo: Laptop/)
    assert.equal(toCreatePayload(d).assetId, 10)
  })

  test('"Otro" deja el ticket sin equipo', () => {
    const d = withEquipment(draft, null)
    assert.equal(d.activo_id, null)
    assert.equal(d.descripcion, 'Desde ayer')
    assert.equal(toCreatePayload(d).assetId, undefined)
  })
})
