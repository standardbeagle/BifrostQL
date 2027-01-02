import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { imageAddressOf } from './image-address';
import { ImageAddressCell } from '../components/address-image';
import type { Column } from '../types/schema';

const column = (format?: string) => ({
    name: 'guid', dbName: 'guid', graphQlName: 'guid', label: 'Guid', paramType: 'String', dbType: 'varchar',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false,
    metadata: format ? { 'display-format': format } : {},
}) as Column;

describe('imageAddressOf', () => {
    it.each([
        ['https://ridge.example/uploads/sunrise.jpg', 'https://ridge.example/uploads/sunrise.jpg'],
        ['http://ridge.example/a.WEBP?w=300', 'http://ridge.example/a.WEBP?w=300'],
        ['http://ridge.example/?p=12', null],
        ['http://ridge.example/?file=a.jpg', null],
        ['/uploads/sunrise.jpg', null],
        ['javascript:alert(1)//a.jpg', null],
        ['data:image/png;base64,AAAA', null],
        ['file:///srv/a.jpg', null],
        [null, null],
    ])('%s -> %s', (value, expected) => {
        expect(imageAddressOf(value, column('image'))).toBe(expected);
    });

    it('treats an address as text in a column not marked image', () => {
        expect(imageAddressOf('https://ridge.example/a.jpg', column())).toBeNull();
    });
});

describe('ImageAddressCell', () => {
    it('loads nothing until it is opened', () => {
        const onOpen = vi.fn();
        render(<ImageAddressCell address="https://ridge.example/sunrise.jpg" onOpen={onOpen} />);
        expect(document.querySelector('img')).toBeNull();
        fireEvent.click(screen.getByRole('button', { name: 'Show picture sunrise.jpg from ridge.example' }));
        expect(onOpen).toHaveBeenCalledTimes(1);
    });
});
