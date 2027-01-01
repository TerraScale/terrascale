import {
  collectionModeToWire,
  fieldTypeToWire,
  onDeleteToWire,
  type CollectionMode,
  type FieldType,
  type OnDeleteAction,
} from './enums.js';
import type {
  CreateCollectionRequest,
  FieldDefinition,
  IndexDefinition,
  JsonValue,
  RelationDefinition,
  StoredDocument,
} from './types.js';

export interface FieldSpec {
  readonly type: FieldType;
  readonly required?: boolean;
  readonly unique?: boolean;
  readonly ref?: string;
  readonly refCollection?: string;
  readonly onDelete?: OnDeleteAction;
  readonly defaultValue?: string;
  readonly searchable?: boolean;
  readonly min?: number;
  readonly max?: number;
  readonly minLength?: number;
  readonly maxLength?: number;
  readonly allowedValues?: readonly string[];
}

export interface RelationSpec {
  readonly targetCollection: string;
  readonly localField: string;
  readonly targetField?: string;
  readonly many?: boolean;
}

export interface IndexSpec {
  readonly name: string;
  readonly fields: readonly string[];
  readonly unique?: boolean;
}

export type FieldsSpec = { readonly [name: string]: FieldSpec };

export type RelationsSpec = { readonly [name: string]: RelationSpec };

export interface CollectionDef<
  TName extends string = string,
  TMode extends CollectionMode = CollectionMode,
  TFields extends FieldsSpec = FieldsSpec,
  TRelations extends RelationsSpec = RelationsSpec,
> {
  readonly name: TName;
  readonly mode: TMode;
  readonly searchUndeclared?: boolean;
  readonly fields: TFields;
  readonly indexes: readonly IndexSpec[];
  readonly relations: TRelations;
}

export type AnyCollectionDef = CollectionDef<string, CollectionMode, FieldsSpec, RelationsSpec>;

export interface DefineCollectionInput<
  TName extends string,
  TMode extends CollectionMode,
  TFields extends FieldsSpec,
  TRelations extends RelationsSpec,
> {
  readonly name: TName;
  readonly mode: TMode;
  readonly searchUndeclared?: boolean;
  readonly fields?: TFields;
  readonly indexes?: readonly IndexSpec[];
  readonly relations?: TRelations;
}

export type SystemFieldKey = 'id' | 'createdAt' | 'updatedAt';

type Simplify<T> = { [K in keyof T]: T[K] } & {};

export type FieldValue<F extends FieldSpec> = F['type'] extends 'text' | 'datetime' | 'ref'
  ? F extends { readonly allowedValues: readonly (infer V extends string)[] }
    ? [V] extends [never]
      ? string
      : V
    : string
  : F['type'] extends 'whole' | 'real'
    ? number
    : F['type'] extends 'bool'
      ? boolean
      : JsonValue;

type RequiredFieldKeys<TFields extends FieldsSpec> = {
  [K in keyof TFields]-?: TFields[K] extends { readonly required: true } ? K : never;
}[keyof TFields] &
  string;

type RequiredInsertKeys<TFields extends FieldsSpec> = {
  [K in keyof TFields]-?: TFields[K] extends { readonly required: true }
    ? TFields[K] extends { readonly defaultValue: string }
      ? never
      : K
    : never;
}[keyof TFields] &
  string;

type DefaultedRequiredKeys<TFields extends FieldsSpec> = {
  [K in keyof TFields]-?: TFields[K] extends { readonly required: true; readonly defaultValue: string } ? K : never;
}[keyof TFields] &
  string;

type OptionalFieldKeys<TFields extends FieldsSpec> = Exclude<keyof TFields & string, RequiredFieldKeys<TFields>>;

type RefFieldKeys<TFields extends FieldsSpec> = {
  [K in keyof TFields]-?: TFields[K] extends { readonly type: 'ref' } ? K : never;
}[keyof TFields] &
  string;

type JsonFieldKeys<TFields extends FieldsSpec> = {
  [K in keyof TFields]-?: TFields[K] extends { readonly type: 'json' } ? K : never;
}[keyof TFields] &
  string;

type InferredRefName<K extends string> = K extends `${infer Base}_id`
  ? Base extends ''
    ? K
    : Base
  : K extends `${infer Base}Id`
    ? Base extends ''
      ? K
      : Base
    : K;

export type InferFieldsData<TFields extends FieldsSpec> = Simplify<
  { -readonly [K in RequiredFieldKeys<TFields>]: FieldValue<TFields[K]> } & {
    -readonly [K in OptionalFieldKeys<TFields>]?: FieldValue<TFields[K]> | null | undefined;
  }
>;

export type InferFieldsInsert<TFields extends FieldsSpec> = Simplify<
  { -readonly [K in RequiredInsertKeys<TFields>]: FieldValue<TFields[K]> } & {
    -readonly [K in DefaultedRequiredKeys<TFields>]?: FieldValue<TFields[K]> | undefined;
  } & {
    -readonly [K in OptionalFieldKeys<TFields>]?: FieldValue<TFields[K]> | null | undefined;
  }
>;

export type InferFieldsUpdate<TFields extends FieldsSpec> = Simplify<
  { -readonly [K in RequiredFieldKeys<TFields>]?: FieldValue<TFields[K]> } & {
    -readonly [K in OptionalFieldKeys<TFields>]?: FieldValue<TFields[K]> | null | undefined;
  }
>;

export type InferCollectionData<TDef extends AnyCollectionDef> = TDef['mode'] extends 'schema'
  ? InferFieldsData<TDef['fields']>
  : TDef['mode'] extends 'hybrid'
    ? InferFieldsData<TDef['fields']> & Record<string, unknown>
    : Record<string, unknown>;

export type InferInsertInput<TDef extends AnyCollectionDef> = TDef['mode'] extends 'schema'
  ? Simplify<InferFieldsInsert<TDef['fields']> & { id?: string }>
  : TDef['mode'] extends 'hybrid'
    ? InferFieldsInsert<TDef['fields']> & { id?: string } & Record<string, unknown>
    : Record<string, unknown>;

export type InferUpdateInput<TDef extends AnyCollectionDef> = TDef['mode'] extends 'schema'
  ? InferFieldsUpdate<TDef['fields']>
  : TDef['mode'] extends 'hybrid'
    ? InferFieldsUpdate<TDef['fields']> & Record<string, unknown>
    : Record<string, unknown>;

export type InferStoredDocument<TDef extends AnyCollectionDef> = StoredDocument<InferCollectionData<TDef>>;

export type CollectionFieldKey<TDef extends AnyCollectionDef> =
  | (keyof TDef['fields'] & string)
  | SystemFieldKey
  | `${JsonFieldKeys<TDef['fields']>}.${string}`
  | (TDef['mode'] extends 'schema' ? never : string & {});

export type CollectionRelationKey<TDef extends AnyCollectionDef> =
  | (keyof TDef['relations'] & string)
  | RefFieldKeys<TDef['fields']>
  | InferredRefName<RefFieldKeys<TDef['fields']>>;

export interface CollectionShape {
  readonly data: object;
  readonly insert: object;
  readonly update: object;
  readonly field: string;
  readonly relation: string;
}

export type ShapeOf<TDef extends AnyCollectionDef> = {
  readonly data: InferCollectionData<TDef>;
  readonly insert: InferInsertInput<TDef>;
  readonly update: InferUpdateInput<TDef>;
  readonly field: CollectionFieldKey<TDef>;
  readonly relation: CollectionRelationKey<TDef>;
};

export type UntypedShape<TData extends object = Record<string, unknown>> = {
  readonly data: TData;
  readonly insert: TData;
  readonly update: Partial<TData>;
  readonly field: (keyof TData & string) | SystemFieldKey | (string & {});
  readonly relation: string;
};

export function defineCollection<
  const TName extends string,
  const TMode extends CollectionMode,
  const TFields extends FieldsSpec = {},
  const TRelations extends RelationsSpec = {},
>(input: DefineCollectionInput<TName, TMode, TFields, TRelations>): CollectionDef<TName, TMode, TFields, TRelations> {
  return Object.freeze({
    name: input.name,
    mode: input.mode,
    ...(input.searchUndeclared === undefined ? {} : { searchUndeclared: input.searchUndeclared }),
    fields: input.fields ?? ({} as TFields),
    indexes: input.indexes ?? [],
    relations: input.relations ?? ({} as TRelations),
  });
}

export function toFieldDefinition(name: string, spec: FieldSpec): FieldDefinition {
  const refCollection = spec.refCollection ?? spec.ref;
  return {
    name,
    type: fieldTypeToWire[spec.type],
    ...(spec.required === undefined ? {} : { required: spec.required }),
    ...(spec.unique === undefined ? {} : { unique: spec.unique }),
    ...(refCollection === undefined ? {} : { refCollection }),
    ...(spec.onDelete === undefined ? {} : { onDelete: onDeleteToWire[spec.onDelete] }),
    ...(spec.defaultValue === undefined ? {} : { defaultValue: spec.defaultValue }),
    ...(spec.searchable === undefined ? {} : { searchable: spec.searchable }),
    ...(spec.min === undefined ? {} : { min: spec.min }),
    ...(spec.max === undefined ? {} : { max: spec.max }),
    ...(spec.minLength === undefined ? {} : { minLength: spec.minLength }),
    ...(spec.maxLength === undefined ? {} : { maxLength: spec.maxLength }),
    ...(spec.allowedValues === undefined ? {} : { allowedValues: [...spec.allowedValues] }),
  };
}

type FieldOptions = Omit<FieldSpec, 'type'>;

type RefOptions = Omit<FieldSpec, 'type' | 'ref' | 'refCollection'>;

export const field = {
  text: <const O extends FieldOptions = {}>(options?: O): { readonly type: 'text' } & O =>
    ({ ...(options ?? ({} as O)), type: 'text' }),
  whole: <const O extends FieldOptions = {}>(options?: O): { readonly type: 'whole' } & O =>
    ({ ...(options ?? ({} as O)), type: 'whole' }),
  real: <const O extends FieldOptions = {}>(options?: O): { readonly type: 'real' } & O =>
    ({ ...(options ?? ({} as O)), type: 'real' }),
  bool: <const O extends FieldOptions = {}>(options?: O): { readonly type: 'bool' } & O =>
    ({ ...(options ?? ({} as O)), type: 'bool' }),
  datetime: <const O extends FieldOptions = {}>(options?: O): { readonly type: 'datetime' } & O =>
    ({ ...(options ?? ({} as O)), type: 'datetime' }),
  json: <const O extends FieldOptions = {}>(options?: O): { readonly type: 'json' } & O =>
    ({ ...(options ?? ({} as O)), type: 'json' }),
  ref: <const O extends RefOptions = {}>(collection: string, options?: O): { readonly type: 'ref'; readonly refCollection: string } & O =>
    ({ ...(options ?? ({} as O)), type: 'ref', refCollection: collection }),
} as const;

export function toRelationDefinition(name: string, spec: RelationSpec): RelationDefinition {
  return {
    name,
    targetCollection: spec.targetCollection,
    localField: spec.localField,
    ...(spec.targetField === undefined ? {} : { targetField: spec.targetField }),
    ...(spec.many === undefined ? {} : { many: spec.many }),
  };
}

export function toIndexDefinition(spec: IndexSpec): IndexDefinition {
  return {
    name: spec.name,
    fields: [...spec.fields],
    ...(spec.unique === undefined ? {} : { unique: spec.unique }),
  };
}

export function toCreateRequest(def: AnyCollectionDef): CreateCollectionRequest {
  const fields = Object.entries(def.fields).map(([name, spec]) => toFieldDefinition(name, spec));
  const indexes = def.indexes.map(toIndexDefinition);
  const relations = Object.entries(def.relations).map(([name, spec]) => toRelationDefinition(name, spec));
  return {
    name: def.name,
    mode: collectionModeToWire[def.mode],
    ...(def.searchUndeclared === undefined ? {} : { searchUndeclared: def.searchUndeclared }),
    ...(fields.length === 0 ? {} : { fields }),
    ...(indexes.length === 0 ? {} : { indexes }),
    ...(relations.length === 0 ? {} : { relations }),
  };
}

export function isCollectionDef(value: unknown): value is AnyCollectionDef {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as Record<string, unknown>;
  return (
    typeof candidate['name'] === 'string' &&
    typeof candidate['mode'] === 'string' &&
    typeof candidate['fields'] === 'object' &&
    candidate['fields'] !== null &&
    !Array.isArray(candidate['fields']) &&
    Array.isArray(candidate['indexes'])
  );
}
