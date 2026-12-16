import type { TicketDraft, EquipmentData, MyAsset } from './types.ts'

// Lógica pura del ticket guiado de Tecsito (sin red ni Vue): pasos, borrador y lo que se envía a POST /api/tickets.
// Nada de aquí escribe: el único punto que crea el ticket es el botón "Crear ticket" de TicketDraftCard.

export const WIZARD_STEPS = 4
export const WIZARD_TITLES = ['¿Qué pasa?', '¿Con qué equipo?', '¿Dónde está?', '¿Qué tan urgente es?'] as const

// Marca que Tecsito deja en la descripción: el resumen del admin cuenta con ella los tickets creados con Tecsito.
// Debe coincidir con GetBriefingHandler.TicketTag (backend).
// shortcut: marca en el texto porque tickets no tiene columna de origen; ver plans/pendientes-dic9.md.
export const TECSITO_TAG = '[Creado con Tecsito]'

export function progressLabel(step: number): string {
  return `Paso ${Math.min(Math.max(step, 1), WIZARD_STEPS)} de ${WIZARD_STEPS}`
}

export interface WizardAnswers {
  categoryId: number | null
  categoryName: string
  title: string
  // Equipo registrado (de "Mis equipos"); null si es otro equipo o ninguno.
  asset: (EquipmentData & { assetId: number }) | null
  // "Otro equipo / no está en la lista": marca y modelo opcionales que escribió quien reporta.
  other: { brand: string; model: string } | null
  locationId: number | null
  locationName: string
  priorityId: number | null
  priorityName: string
  priorityCode: string
}

export function emptyAnswers(): WizardAnswers {
  return { categoryId: null, categoryName: '', title: '', asset: null, other: null, locationId: null, locationName: '', priorityId: null, priorityName: '', priorityCode: '' }
}

/** ¿Se puede pasar de este paso al siguiente? */
export function stepComplete(step: number, a: WizardAnswers, equipmentChosen: boolean): boolean {
  if (step === 1) return a.categoryId !== null && a.title.trim().length > 0
  if (step === 2) return equipmentChosen
  if (step === 3) return true // la ubicación se puede dejar en "No sé"
  return a.priorityId !== null
}

/** Datos del equipo, tal cual están registrados (no los escribe a mano la persona); "otro equipo" lleva lo que dijo. */
export function equipmentOf(a: WizardAnswers): EquipmentData | null {
  if (a.asset) return { ...a.asset }
  if (a.other) return { inventario: null, tipo: null, marca: a.other.brand.trim() || null, modelo: a.other.model.trim() || null, serie: null, ubicacion: null }
  return null
}

/** Bloque estructurado para la descripción: así el ADMIN ve marca, modelo y serie aunque el ticket no abra la ficha. */
export function equipmentBlock(e: EquipmentData | null, registered: boolean): string {
  if (!e) return ''
  const lines = [
    e.tipo && `Tipo: ${e.tipo}`,
    e.marca && `Marca: ${e.marca}`,
    e.modelo && `Modelo: ${e.modelo}`,
    e.serie && `Número de serie: ${e.serie}`,
    e.inventario && `Número de inventario: ${e.inventario}`,
    e.ubicacion && `Ubicación del equipo: ${e.ubicacion}`,
  ].filter(Boolean)
  if (lines.length === 0) return ''
  return `Datos del equipo${registered ? '' : ' (los dio la persona; no está en el inventario)'}:\n${lines.map((l) => `- ${l}`).join('\n')}`
}

/** Borrador final (tarjeta de confirmación). null mientras falte algo: no hay ticket sin los 4 pasos. */
export function buildDraft(a: WizardAnswers): TicketDraft | null {
  if (a.categoryId === null || !a.title.trim() || a.priorityId === null) return null
  const equipo = equipmentOf(a)
  return {
    categoria_id: a.categoryId,
    categoria: a.categoryName,
    titulo: a.title.trim().slice(0, 200),
    descripcion: equipmentBlock(equipo, a.asset !== null) || null,
    activo_id: a.asset?.assetId ?? null,
    equipo: a.asset?.inventario ?? null,
    equipo_datos: equipo,
    ubicacion_id: a.locationId,
    ubicacion: a.locationId === null ? null : a.locationName,
    prioridad_id: a.priorityId,
    prioridad: a.priorityName,
  }
}

/** Cuerpo de POST /api/tickets (mismo de la pantalla Tickets). Agrega la marca de Tecsito. */
export function toCreatePayload(draft: TicketDraft) {
  const description = [draft.descripcion?.trim(), TECSITO_TAG].filter(Boolean).join('\n\n')
  return {
    categoryId: draft.categoria_id,
    priorityId: draft.prioridad_id ?? undefined,
    // Una sola línea: la API rechaza saltos de línea en el título (va al asunto del aviso por correo).
    title: draft.titulo.replace(/\s+/g, ' ').trim(),
    description,
    assetId: draft.activo_id ?? undefined,
    locationId: draft.ubicacion_id ?? undefined,
  }
}

/**
 * Borrador del chat libre (proponer_ticket) sin equipo: la tarjeta pregunta cuál de "Mis equipos" falla.
 * null = "Otro / no es de un equipo" (el borrador queda igual). Con equipo, liga el activo y agrega sus datos.
 */
export function withEquipment(draft: TicketDraft, asset: MyAsset | null): TicketDraft {
  if (!asset) return { ...draft, activo_id: null, equipo: null, equipo_datos: null }
  const e: EquipmentData = {
    inventario: asset.inventoryCode, tipo: asset.assetTypeName, marca: asset.manufacturerName,
    modelo: asset.modelName, serie: asset.serialNumber, ubicacion: asset.locationName,
  }
  const descripcion = [draft.descripcion?.trim(), equipmentBlock(e, true)].filter(Boolean).join('\n\n')
  return { ...draft, activo_id: asset.assetId, equipo: asset.inventoryCode, equipo_datos: e, descripcion }
}
