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

/** "a whole number from 1 to 10", "a whole number of at least 1". */
export function integerRangeText(min: number, max?: number): string {
  return max === undefined ? `a whole number of at least ${min.toLocaleString()}` : `a whole number from ${min.toLocaleString()} to ${max.toLocaleString()}`;
}

type PassThrough = Omit<InputHTMLAttributes<HTMLInputElement>, "type" | "value" | "defaultValue" | "onChange" | "min" | "max">;

export interface IntegerInputProps extends PassThrough {
  /** The last valid value; null is "blank" and only meaningful with `allowBlank`. */
  value: number | null;
  /** Called only with a valid value (or null for blank when `allowBlank`). Never with what was refused. */
  onValueChange: (value: number | null) => void;
  min: number;
  max?: number;
  /** Blank text is a value (null): "no limit", "server cap". */
  allowBlank?: boolean;
  /** Names the field in the refusal message: "Row limit must be …". */
  fieldName: string;
}

/**
 * The app's one whole-number field (A-15, A-17). Invalid text is refused, not
 * converted: the field says why (aria-invalid plus a message) and the value the
 * caller holds stays the last valid one. On blur the text goes back to that
 * value. A Number(text) or Math.floor(text) at the call site widened a query
 * ("0" became no row limit) or hid a diagram's neighbours ("-1" hops).
 */
export function IntegerInput({ value, onValueChange, min, max, step = 1, allowBlank = false, fieldName, onBlur, className, ...rest }: IntegerInputProps) {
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
  const message = `${fieldName} must be ${integerRangeText(min, max)}${allowBlank ? ", or blank" : ""}.`;

  return (
    <>
      <input
        {...rest}
        type="number"
        inputMode="numeric"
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
          const next = blank ? null : parseIntegerInRange(text, min, max);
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
