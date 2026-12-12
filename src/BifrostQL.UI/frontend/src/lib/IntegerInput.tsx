import { useEffect, useId, useRef, useState, type InputHTMLAttributes } from "react";

/**
 * A whole number in [min, max], or null for blank text (only when blank is
 * allowed). Anything else — "0" under a minimum of 1, "-1", "1.5", "11" over a
 * maximum of 10, text the browser could not parse — is null too, and
 * {@link IntegerInput} keeps its last valid value for it.
 */
export function parseIntegerInRange(text: string, min: number, max?: number): number | null {
  const trimmed = text.trim();
  if (!/^[+-]?\d+$/.test(trimmed)) return null;
  const n = Number(trimmed);
  if (!Number.isSafeInteger(n) || n < min || (max !== undefined && n > max)) return null;
  return n;
}

/**
 * A finite number in [min, max] (either bound optional), or null. Plain decimal
 * text only: "1.5", "-2", ".5", "1e3". Anything else, or a value out of range,
 * is null, and {@link DecimalInput} keeps its last valid value for it.
 */
export function parseDecimalInRange(text: string, min?: number, max?: number): number | null {
  const trimmed = text.trim();
  if (!/^[+-]?(\d+\.?\d*|\.\d+)(e[+-]?\d+)?$/i.test(trimmed)) return null;
  const n = Number(trimmed);
  if (!Number.isFinite(n) || (min !== undefined && n < min) || (max !== undefined && n > max)) return null;
  return n;
}

/** "a number", "a number from 0 to 1", "a number of at least 0", "a number of at most 1". */
export function decimalRangeText(min?: number, max?: number): string {
  if (min !== undefined && max !== undefined) return `a number from ${min.toLocaleString()} to ${max.toLocaleString()}`;
  if (min !== undefined) return `a number of at least ${min.toLocaleString()}`;
  if (max !== undefined) return `a number of at most ${max.toLocaleString()}`;
  return "a number";
}

/** "a whole number from 1 to 10", "a whole number of at least 1". */
export function integerRangeText(min: number, max?: number): string {
  return max === undefined ? `a whole number of at least ${min.toLocaleString()}` : `a whole number from ${min.toLocaleString()} to ${max.toLocaleString()}`;
}

type PassThrough = Omit<InputHTMLAttributes<HTMLInputElement>, "type" | "value" | "defaultValue" | "onChange" | "min" | "max">;

interface RefusingNumberProps extends PassThrough {
  /** The last valid value; null is "blank" and only meaningful with `allowBlank`. */
  value: number | null;
  /** Called only with a valid value (or null for blank when `allowBlank`). Never with what was refused. */
  onValueChange: (value: number | null) => void;
  min?: number;
  max?: number;
  /** Blank text is a value (null): "no limit", "server cap", "no target". */
  allowBlank?: boolean;
  /** Names the field in the refusal message: "Row limit must be …". */
  fieldName: string;
}

export interface IntegerInputProps extends RefusingNumberProps {
  min: number;
}

export type DecimalInputProps = RefusingNumberProps;

/**
 * The app's one whole-number field (A-15, A-17). Invalid text is refused, not
 * converted: the field says why (aria-invalid plus a message) and the value the
 * caller holds stays the last valid one. On blur the text goes back to that
 * value. A Number(text) or Math.floor(text) at the call site widened a query
 * ("0" became no row limit) or hid a diagram's neighbours ("-1" hops).
 */
export function IntegerInput({ min, max, step = 1, ...rest }: IntegerInputProps) {
  return <RefusingNumberInput {...rest} min={min} max={max} step={step} inputMode="numeric"
    parse={(text) => parseIntegerInRange(text, min, max)} rangeText={integerRangeText(min, max)} />;
}

/**
 * {@link IntegerInput}'s sibling for a value that may have a fraction (a chart
 * target). Same refusal: invalid text is never turned into blank or a clamp.
 */
export function DecimalInput({ min, max, step = "any", ...rest }: DecimalInputProps) {
  return <RefusingNumberInput {...rest} min={min} max={max} step={step} inputMode="decimal"
    parse={(text) => parseDecimalInRange(text, min, max)} rangeText={decimalRangeText(min, max)} />;
}

interface RefusingNumberInputProps extends RefusingNumberProps {
  parse: (text: string) => number | null;
  /** "a whole number from 1 to 10": what the refusal says the field takes. */
  rangeText: string;
}

/** The one refusing number box; {@link IntegerInput} and {@link DecimalInput} give it a parser. */
function RefusingNumberInput({ value, onValueChange, min, max, step, parse, rangeText, allowBlank = false, fieldName, onBlur, className, ...rest }: RefusingNumberInputProps) {
  const shown = value === null ? "" : String(value);
  const [draft, setDraft] = useState(shown);
  const [invalid, setInvalid] = useState(false);
  const messageId = useId();
  const valueRef = useRef(value);
  // A value set from outside (a saved design opened) replaces the text, unless
  // the text already reads as that value.
  useEffect(() => {
    if (valueRef.current === value) return;
    valueRef.current = value;
    setDraft(value === null ? "" : String(value));
    setInvalid(false);
  }, [value]);
  const message = `${fieldName} must be ${rangeText}${allowBlank ? ", or blank" : ""}.`;

  return (
    <>
      <input
        {...rest}
        type="number"
        min={min}
        max={max}
        step={step}
        value={draft}
        className={className}
        aria-invalid={invalid || undefined}
        aria-describedby={invalid ? messageId : rest["aria-describedby"]}
        onChange={(e) => {
          const text = e.target.value;
          setDraft(text);
          // An <input type=number> reports unparsable text ("1e", "-") as "",
          // with validity.badInput set: that is not a blank.
          const blank = text.trim() === "" && !e.target.validity?.badInput;
          const next = blank ? null : parse(text);
          if (blank ? allowBlank : next !== null) {
            setInvalid(false);
            valueRef.current = next;
            if (next !== value) onValueChange(next);
          } else {
            setInvalid(true);
          }
        }}
        onBlur={(e) => {
          if (invalid) {
            setDraft(shown);
            setInvalid(false);
          }
          onBlur?.(e);
        }}
      />
      {invalid && (
        <span id={messageId} role="alert" className="bifrost-input-error">
          {message} Keeping {value === null ? "it blank" : value.toLocaleString()}.
        </span>
      )}
    </>
  );
}
