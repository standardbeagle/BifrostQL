import { describe, it, expect } from 'vitest';
import { render } from '@testing-library/react';
import { ContentEditor } from './content-editor';

describe('ContentEditor binary size', () => {
    // The base64 padding was counted: a 395-byte value read "396 bytes".
    it.each([395, 396, 397])('says %i bytes for a %i-byte value', (size) => {
        const { container } = render(<ContentEditor name="content" label="Content" dbType="varbinary(max)" value={btoa('x'.repeat(size))} onChange={() => {}} onBlur={() => {}} />);
        expect(container.textContent).toContain(`(binary, ${size} bytes)`);
    });
});
