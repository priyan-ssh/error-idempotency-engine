-- Broad, non-overlapping domains that agents pick from. Specifics (service, version) belong in context.
-- Tie-break: choose the component that raised the error, not the one affected.
INSERT INTO Domains (name, description, shape_version) VALUES
    ('database', 'Raised by a database server or client: Postgres, MySQL, Redis, connection pools, migrations', 'v1'),
    ('os',       'Raised by the operating system: permissions, disk, memory, processes, systemd, drivers, WSL', 'v1'),
    ('network',  'Raised by connectivity: DNS, TLS, timeouts, proxies, ports, firewalls, raw socket errors', 'v1'),
    ('app',      'Raised by application code or its runtime: exceptions, null references, bad configuration', 'v1'),
    ('build',    'Raised by tooling: compilers, package managers, containers, CI', 'v1')
ON CONFLICT (name) DO NOTHING;

UPDATE Domains
SET description = 'None of the other domains fit, or you are unsure'
WHERE name = 'default';
