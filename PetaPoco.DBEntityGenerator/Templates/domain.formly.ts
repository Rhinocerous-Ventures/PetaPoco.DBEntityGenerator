import type { AbstractControl } from '@angular/forms';
import { merge as mergeStreams } from 'rxjs';
import { tap } from 'rxjs/operators';
import type { ConfigOption, FormlyFieldConfig } from '@ngx-formly/core';
import {
  domainSchema,
  type CoreCheck,
  type CoreColumnSchema,
  type CoreColumnType,
  type CoreEntitySchema,
  type CoreOperand,
  type CoreRule,
  type DomainEntityName,
} from './domain.schema';

/**
 * Formly 11 fields for an entity of the domain schema:
 *
 *   fields = fieldsFor('Order', { overrides: { notes: { type: 'textarea' }, internalCode: false } });
 *
 * Register the messages once: `provideFormlyCore([coreFormlyConfig, yourConfig])`.
 */
export interface CoreFieldsOptions {
  /** Merged into the generated field of a property (`props` and `validators` are merged key by key; a `hooks` of yours replaces the generated one); `false` leaves the property out. */
  overrides?: { [property: string]: FormlyFieldConfig | false };
  /** Only these properties, in this order. */
  include?: readonly string[];
  exclude?: readonly string[];
  /** Also the columns nobody fills in (identity, computed, audit), as disabled fields. */
  includeReadOnly?: boolean;
}

export const coreFormlyConfig: ConfigOption = {
  validationMessages: [
    { name: 'required', message: 'This field is required.' },
    { name: 'notNull', message: 'This field is required.' },
    { name: 'maxLength', message: (_error, field) => `At most ${field.props?.maxLength} characters.` },
    { name: 'maxlength', message: (_error, field) => `At most ${field.props?.maxLength} characters.` },
    { name: 'server', message: (error: unknown) => (typeof error === 'string' ? error : JSON.stringify(error)) },
  ],
};

export function fieldsFor(entity: DomainEntityName, options: CoreFieldsOptions = {}): FormlyFieldConfig[] {
  const schema: CoreEntitySchema = domainSchema[entity];
  const names = options.include ?? Object.keys(schema.columns);
  const fields: FormlyFieldConfig[] = [];

  for (const name of names) {
    const column = schema.columns[name];
    if (!column || column.type === 'binary' || column.type === 'unknown') continue;
    if (options.exclude?.includes(name)) continue;
    if (column.readOnly && !options.includeReadOnly) continue;

    const override = options.overrides?.[name];
    if (override === false) continue;

    const field = buildField(schema, name, column);
    fields.push(override ? merge(field, override) : field);
  }

  return fields;
}

function buildField(schema: CoreEntitySchema, name: string, column: CoreColumnSchema): FormlyFieldConfig {
  const label = humanize(name);
  const props: NonNullable<FormlyFieldConfig['props']> = { label, disabled: column.readOnly === true };
  // SQL accepts '' in a NOT NULL text column, and so do the generated C# rules, so text is only checked for a missing value (below), never for emptiness.
  const required = isRequired(column);
  if (required && column.type !== 'string') props.required = true;

  let type = 'input';
  switch (column.type) {
    case 'string':
      if (column.maxLength !== undefined) props.maxLength = column.maxLength;
      if (column.maxLength === undefined || column.maxLength > 255) type = 'textarea';
      else props['type'] = 'text';
      break;
    case 'integer':
      props['type'] = 'number';
      props['step'] = 1;
      break;
    case 'number':
      props['type'] = 'number';
      break;
    case 'boolean':
      type = 'checkbox';
      break;
    case 'date':
      props['type'] = 'date';
      break;
    case 'datetime':
      props['type'] = 'datetime-local';
      break;
    case 'time':
      props['type'] = 'time';
      break;
    default:
      props['type'] = 'text';
  }

  const validators: { [name: string]: { expression: (control: AbstractControl, field: FormlyFieldConfig) => boolean; message: () => string } } = {};
  for (const check of column.checks ?? []) {
    validators[check.name] = checkValidator(check, schema, label);
  }
  if (required && column.type === 'string') {
    validators['notNull'] = { expression: (control) => control.value !== null && control.value !== undefined, message: () => `${label} is required.` };
  }

  const range = dateRangeValidator(column, label);
  if (range) validators['dateRange'] = range;

  // A check over several columns sits on each of them, so it is still enforced when one is left out of the form, and each of them
  // revalidates when another changes (hooks.onInit returns a stream Formly unsubscribes from when the field is destroyed).
  const crossed = (schema.tableChecks ?? []).filter((c) => c.columns.includes(name));
  for (const check of crossed) {
    validators[check.name] = checkValidator(check, schema, label);
  }

  const field: FormlyFieldConfig = { key: name, type, props };
  if (Object.keys(validators).length > 0) field.validators = validators;

  const others = [...new Set(crossed.flatMap((c) => c.columns).filter((c) => c !== name))];
  if (others.length > 0) {
    field.hooks = {
      onInit: (self) =>
        mergeStreams(...others.flatMap((other) => self.form?.get(other)?.valueChanges ?? [])).pipe(
          tap(() => self.formControl?.updateValueAndValidity({ emitEvent: false })),
        ),
    };
  }

  return field;
}

// The range of a datetime or smalldatetime column (a date column is held to 0001-01-01 .. 9999-12-31, which every date input already is). An empty value passes.
function dateRangeValidator(column: CoreColumnSchema, label: string) {
  if (column.minDate === undefined && column.maxDateExclusive === undefined) return undefined;
  const min = column.minDate === undefined ? Number.NEGATIVE_INFINITY : Date.parse(column.minDate);
  const max = column.maxDateExclusive === undefined ? Number.POSITIVE_INFINITY : Date.parse(column.maxDateExclusive);
  return {
    expression: (control: AbstractControl): boolean => {
      const value: unknown = control.value;
      if (value === null || value === undefined || value === '') return true;
      const time = Date.parse(toText(value));
      return Number.isNaN(time) || (time >= min && time < max);
    },
    message: () => `${label} is outside the range the database accepts.`,
  };
}

// A boolean is never "required" in Formly's sense (that would force the box to be ticked), and a column with a default fills itself.
function isRequired(column: CoreColumnSchema): boolean {
  return !column.nullable && !column.readOnly && !column.hasDefault && column.type !== 'boolean';
}

function checkValidator(check: CoreCheck, schema: CoreEntitySchema, label: string) {
  return {
    expression: (_control: AbstractControl, field: FormlyFieldConfig): boolean => evaluate(check.rule, (field.model ?? {}) as Model, schema.columns) !== false,
    message: () => `${label} does not satisfy ${check.description}.`,
  };
}

function merge(field: FormlyFieldConfig, override: FormlyFieldConfig): FormlyFieldConfig {
  return {
    ...field,
    ...override,
    props: { ...field.props, ...override.props },
    validators: { ...field.validators, ...override.validators },
  };
}

function humanize(property: string): string {
  const spaced = property.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replaceAll('_', ' ').trim();
  return spaced.charAt(0).toUpperCase() + spaced.slice(1);
}

/**
 * Shows the errors of a 400 response (`validationErrors`, keyed by property path such as `customerName` or `lines[0].qty`) on the form's controls.
 * Returns the messages that belong to no control (model-level errors, or a property the form does not have) to show elsewhere.
 */
export function applyServerErrors(form: AbstractControl, errors: { [path: string]: readonly string[] } | null | undefined): string[] {
  const unmatched: string[] = [];
  if (!errors) return unmatched;

  for (const [path, messages] of Object.entries(errors)) {
    const text = messages.join(' ');
    const control = path ? form.get(path.replace(/\[(\d+)\]/g, '.$1').replace(/^\./, '')) : null;
    if (control) {
      control.setErrors({ ...control.errors, server: text });
      control.markAsTouched();
    } else {
      unmatched.push(text);
    }
  }

  return unmatched;
}

// --- check constraints -------------------------------------------------------------------------------------------------------------------------
// SQL semantics: a comparison with a missing value is unknown, and a check passes unless it is definitely false.

type Model = { [property: string]: unknown };
type Columns = { readonly [property: string]: CoreColumnSchema };
type Tri = boolean | null;
type Scalar = string | number | boolean;
interface Typed {
  value: Scalar;
  type: CoreColumnType;
}

function evaluate(rule: CoreRule, model: Model, columns: Columns): Tri {
  if ('all' in rule) return junction(rule.all, true, model, columns);
  if ('any' in rule) return junction(rule.any, false, model, columns);

  if ('not' in rule) {
    const result = evaluate(rule.not, model, columns);
    return result === null ? null : !result;
  }

  const left = operand(rule.left, model, columns);
  const right = operand(rule.right, model, columns);
  if (left === null || right === null) return null;
  return compare(rule.op, left, right, rule.ignoreCase === true);
}

// `all` is false at the first false and unknown if any is unknown; `any` is the mirror image.
function junction(items: readonly CoreRule[], isAll: boolean, model: Model, columns: Columns): Tri {
  let unknown = false;
  for (const item of items) {
    const result = evaluate(item, model, columns);
    if (result === !isAll) return !isAll;
    if (result === null) unknown = true;
  }
  return unknown ? null : isAll;
}

function compare(op: string, left: Typed, right: Typed, ignoreCase: boolean): Tri {
  const isDate = (t: CoreColumnType) => t === 'date' || t === 'datetime';
  if (left.type === 'time' || right.type === 'time') {
    return apply(op, seconds(toText(left.value)), seconds(toText(right.value)));
  }

  if (isDate(left.type) || isDate(right.type)) {
    return apply(op, Date.parse(toText(left.value)), Date.parse(toText(right.value)));
  }

  if (left.type === 'boolean' || right.type === 'boolean') {
    return apply(op, truth(left.value), truth(right.value));
  }

  const isText = (t: CoreColumnType) => t === 'string' || t === 'guid';
  if (isText(left.type) || isText(right.type)) {
    const text = (v: Scalar) => {
      const trimmed = trimEnd(toText(v));
      return ignoreCase || left.type === 'guid' ? trimmed.toLowerCase() : trimmed;
    };
    return apply(op, text(left.value), text(right.value));
  }

  return apply(op, Number(left.value), Number(right.value));
}

// A SQL time arrives as "17:00", "17:00:00" or "17:00:00.1234567" (System.Text.Json writes a TimeSpan as "[d.]hh:mm:ss[.fffffff]"); NaN when it is none of those.
function seconds(text: string): number {
  const match = /^(?:(\d+)\.)?(\d{1,2}):(\d{2})(?::(\d{2})(\.\d+)?)?$/.exec(text.trim());
  if (!match) return Number.NaN;
  return Number(match[1] ?? 0) * 86400 + Number(match[2]) * 3600 + Number(match[3]) * 60 + Number(match[4] ?? 0) + Number(match[5] ?? 0);
}

function toText(value: unknown): string {
  return typeof value === 'string' ? value : `${value as number | boolean}`;
}

function trimEnd(text: string): string {
  let end = text.length;
  while (end > 0 && text[end - 1] === ' ') end--;
  return text.slice(0, end);
}

function trimStart(text: string): string {
  let start = 0;
  while (start < text.length && text[start] === ' ') start++;
  return text.slice(start);
}

function operand(source: CoreOperand, model: Model, columns: Columns): Typed | null {
  if ('value' in source) return { value: source.value, type: typeof source.value === 'boolean' ? 'boolean' : 'integer' };
  if ('text' in source) return { value: source.text, type: 'string' };

  const name = 'column' in source ? source.column : source.length;
  const type = columns[name]?.type ?? 'unknown';
  const raw = model[name];
  if (raw === null || raw === undefined || (raw === '' && type !== 'string')) return null;

  if ('column' in source) return { value: raw as Scalar, type };

  // SQL len() ignores trailing spaces; ltrim also drops leading ones.
  let text = trimEnd(toText(raw));
  if (source.trimLeading) text = trimStart(text);
  return { value: text.length, type: 'integer' };
}

function truth(value: Scalar): boolean {
  return value === true || value === 1 || value === '1' || value === 'true';
}

function apply<T extends Scalar>(op: string, a: T, b: T): Tri {
  if (typeof a === 'number' && (Number.isNaN(a) || Number.isNaN(b as number))) return null;

  switch (op) {
    case '=':
      return a === b;
    case '<>':
      return a !== b;
    case '>':
      return a > b;
    case '>=':
      return a >= b;
    case '<':
      return a < b;
    default:
      return a <= b;
  }
}
