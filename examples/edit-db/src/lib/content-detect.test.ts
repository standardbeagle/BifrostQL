import { describe, expect, it } from 'vitest';
import { binaryByteLength, detectContentKind, isBinaryDbType, isJsonDbType, isLongTextDbType } from './content-detect';

describe('isJsonDbType', () => {
    it('recognizes native JSON dbTypes case-insensitively', () => {
        expect(isJsonDbType('json')).toBe(true);
        expect(isJsonDbType('JSON')).toBe(true);
        expect(isJsonDbType('jsonb')).toBe(true);
    });

    it('rejects non-JSON dbTypes', () => {
        expect(isJsonDbType('nvarchar')).toBe(false);
        expect(isJsonDbType('text')).toBe(false);
    });
});

describe('detectContentKind JSON handling', () => {
    it('detects JSON by value heuristic', () => {
        expect(detectContentKind('{"a":1}')).toBe('json');
        expect(detectContentKind('[1,2,3]')).toBe('json');
    });

    it('trusts a native JSON dbType even when the value is not bracketed', () => {
        // A JSON scalar value (top-level string/number) still declared as json.
        expect(detectContentKind('42', 'jsonb')).toBe('json');
        expect(detectContentKind('"hello"', 'json')).toBe('json');
    });

    it('does not treat plain text in a non-JSON column as JSON', () => {
        expect(detectContentKind('hello world', 'nvarchar')).toBe('text');
    });
});

// CodeQL js/polynomial-redos: each input below backtracked quadratically
// through the old regex (seconds to minutes at this length); the fixed code
// is linear and answers in well under a millisecond. The budget is wide so
// only the quadratic shape can miss it.

describe('dbType argument stripping', () => {
    it('answers for a type of many ( and no ) in linear time', () => {
        const dbType = 'varbinary' + '('.repeat(100_000);
        const started = performance.now();
        expect(isBinaryDbType(dbType)).toBe(false);
        expect(isJsonDbType(dbType)).toBe(false);
        expect(isLongTextDbType(dbType)).toBe(false);
        expect(performance.now() - started).toBeLessThan(500);
    });

    it('still strips the first ( through the last )', () => {
        expect(isBinaryDbType('VARBINARY(MAX)')).toBe(true);
        expect(isLongTextDbType('nvarchar(max)')).toBe(true);
        expect(isLongTextDbType('text')).toBe(true);
        expect(isBinaryDbType('varchar(10)')).toBe(false);
    });
});

describe('binaryByteLength', () => {
    it.each([['', 0], ['AA==', 1], ['AAA=', 2], ['AAAA', 3], ['/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDA==', 43]] as const)(
        '%s decodes to %i bytes', (base64, bytes) => {
            expect(binaryByteLength(base64)).toBe(bytes);
        });
});
