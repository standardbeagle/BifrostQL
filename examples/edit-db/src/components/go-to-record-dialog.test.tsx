import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { Column, Table } from '@/types/schema';

const query = vi.fn();
vi.mock('@/common/fetcher', () => ({ useFetcher: () => ({ query }) }));

import { GoToRecordDialog } from './go-to-record-dialog';

const col = (name: string, label: string, paramType: string): Column => ({
    dbName: name, graphQlName: name, name, label, paramType, dbType: 'int',
    isPrimaryKey: true, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
});
// The blog's post_tags: a composite key of two integers.
const postTags: Table = {
    dbName: 'post_tags', graphQlName: 'post_tags', name: 'post_tags', label: 'Post Tags', labelColumn: 'post_id',
    primaryKeys: ['post_id', 'tag_id'], isEditable: true, metadata: {},
    columns: [col('post_id', 'Post Id', 'Int!'), col('tag_id', 'Tag Id', 'Int!')],
    multiJoins: [], singleJoins: [],
};

function setup() {
    const onFound = vi.fn();
    const onOpenChange = vi.fn();
    render(<GoToRecordDialog table={postTags} open onOpenChange={onOpenChange} onFound={onFound} />);
    fireEvent.change(screen.getByLabelText('Post Id'), { target: { value: '3' } });
    fireEvent.change(screen.getByLabelText('Tag Id'), { target: { value: '5' } });
    return { onFound, onOpenChange };
}

beforeEach(() => query.mockReset());

describe('GoToRecordDialog', () => {
    // R2-03: "Open a Order Lines row by its key columns".
    it('describes itself without an article that depends on the table label', () => {
        render(<GoToRecordDialog table={{ ...postTags, label: 'Order Lines' }} open onOpenChange={vi.fn()} onFound={vi.fn()} />);
        expect(screen.getByRole('dialog')).toHaveAccessibleDescription('Open a row in Order Lines by its key columns.');
    });

    it('looks the composite key up on every key column and opens the row it finds', async () => {
        query.mockResolvedValue({ value: { data: [{ post_id: 3, tag_id: 5 }] } });
        const { onFound, onOpenChange } = setup();
        fireEvent.click(screen.getByRole('button', { name: 'Go' }));
        await waitFor(() => expect(onFound).toHaveBeenCalledWith({ post_id: '3', tag_id: '5' }));
        const [text, variables] = query.mock.calls[0];
        expect(text).toContain('{and: [{post_id: {_eq: $pk_post_id}}, {tag_id: {_eq: $pk_tag_id}}]}');
        expect(variables).toEqual({ pk_post_id: 3, pk_tag_id: 5 });
        expect(onOpenChange).toHaveBeenCalledWith(false);
    });

    it('says clearly when no row has the key, and stays open', async () => {
        query.mockResolvedValue({ value: { data: [] } });
        const { onFound, onOpenChange } = setup();
        fireEvent.click(screen.getByRole('button', { name: 'Go' }));
        expect(await screen.findByRole('alert')).toHaveTextContent('No Post Tags row has Post Id 3, Tag Id 5.');
        expect(onFound).not.toHaveBeenCalled();
        expect(onOpenChange).not.toHaveBeenCalledWith(false);
        expect(screen.getByLabelText('Post Id')).toHaveAccessibleDescription('No Post Tags row has Post Id 3, Tag Id 5.');
    });

    it('refuses a malformed key without a query, on the column at fault', async () => {
        const { onFound } = setup();
        fireEvent.change(screen.getByLabelText('Tag Id'), { target: { value: '5.5' } });
        fireEvent.click(screen.getByRole('button', { name: 'Go' }));
        expect(await screen.findByRole('alert')).toHaveTextContent('Tag Id is a whole number.');
        expect(screen.getByLabelText('Tag Id')).toHaveFocus();
        expect(screen.getByLabelText('Post Id')).not.toHaveAttribute('aria-invalid');
        expect(query).not.toHaveBeenCalled();
        expect(onFound).not.toHaveBeenCalled();
    });

    // A-19: the raw GraphQL conversion error was shown verbatim.
    it('refuses a key past its column range beside that column, without a lookup', async () => {
        const course: Table = {
            ...postTags, label: 'Course', primaryKeys: ['code', 'term'],
            columns: [col('code', 'Course Code', 'String!'), col('term', 'Term', 'Short!')],
        };
        render(<GoToRecordDialog table={course} open onOpenChange={vi.fn()} onFound={vi.fn()} />);
        fireEvent.change(screen.getByLabelText('Course Code'), { target: { value: 'BIO101' } });
        fireEvent.change(screen.getByLabelText('Term'), { target: { value: '99999' } });
        fireEvent.click(screen.getByRole('button', { name: 'Go' }));
        expect(await screen.findByRole('alert')).toHaveTextContent('Term must be between -32768 and 32767.');
        expect(screen.getByLabelText('Term')).toHaveFocus();
        expect(screen.getByLabelText('Term')).toHaveAttribute('aria-invalid', 'true');
        expect(screen.getByLabelText('Course Code')).not.toHaveAttribute('aria-invalid');
        expect(query).not.toHaveBeenCalled();
    });

    it("never shows the server's conversion text when the lookup is refused", async () => {
        const refusal = "Variable '$pk_tag_id' is invalid. Unable to convert '5' to 'Int'";
        query.mockRejectedValueOnce(Object.assign(new Error(refusal), { errors: [{ message: refusal }] }));
        setup();
        fireEvent.click(screen.getByRole('button', { name: 'Go' }));
        const alert = await screen.findByRole('alert');
        expect(alert).toHaveTextContent('Tag Id is not a value this key can hold.');
        expect(alert.textContent).not.toMatch(/Variable|convert/);
        expect(screen.getByLabelText('Tag Id')).toHaveFocus();
    });
});
