-- On top of the quickstart film's shop.sql: the shop's people and their teams.
-- <hash:name> is filled in per take (ASP.NET Core's PasswordHasher format).
CREATE TABLE staff (
    id            INT IDENTITY PRIMARY KEY,
    username      NVARCHAR(50)  NOT NULL UNIQUE,
    full_name     NVARCHAR(100) NOT NULL,
    email         NVARCHAR(200) NOT NULL,
    password_hash NVARCHAR(200) NOT NULL,
    active        BIT           NOT NULL DEFAULT 1
);
CREATE TABLE teams (
    id          INT IDENTITY PRIMARY KEY,
    name        NVARCHAR(50)  NOT NULL UNIQUE,
    description NVARCHAR(200) NOT NULL
);
CREATE TABLE team_members (
    team_id  INT NOT NULL REFERENCES teams(id),
    staff_id INT NOT NULL REFERENCES staff(id),
    PRIMARY KEY (team_id, staff_id)
);
INSERT INTO staff (username, full_name, email, password_hash) VALUES
    ('mia',     'Mia Torres',              'mia@example.com',     '<hash:mia>'),
    ('leo',     'Leo Grant',               'leo@example.com',     '<hash:leo>'),
    ('priya',   'Priya Shah',              'priya@example.com',   '<hash:priya>'),
    ('grafana', 'Grafana service account', 'grafana@example.com', '<hash:grafana>');
INSERT INTO teams (name, description) VALUES
    ('managers', 'Store managers'), ('warehouse', 'Warehouse crew'), ('support', 'Customer support');
INSERT INTO team_members (team_id, staff_id) VALUES (1, 1), (2, 2), (3, 3);
GO
