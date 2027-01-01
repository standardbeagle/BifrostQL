import { describe, it, expect } from 'vitest';
import { jsonTextProblem, plainParserMessage } from './json-text';

describe('jsonTextProblem', () => {
    it('is null for JSON', () => expect(jsonTextProblem('[1]')).toBeNull());

    // The desktop app runs in the system webview, so each engine's wording shows.
    it.each([
        [`Unexpected token 'o', "oops {\\"secret\\"}" is not valid JSON`, `Unexpected token 'o'`],
        [`Unexpected token '}', ..."a": 1, }" is not valid JSON`, `Unexpected token '}'`],
        ['Expected property name in JSON at position 8 (line 1 column 9)', 'Expected property name at line 1, column 9'],
        ['JSON.parse: expected property name at line 1 column 9 of the JSON data', 'expected property name at line 1 column 9'],
        ["JSON Parse error: Expected '}'", "Expected '}'"],
        ['Unexpected end of JSON input', 'Unexpected end of JSON input'],
    ])('rewords %s', (raw, plain) => expect(plainParserMessage(raw)).toBe(plain));
});
