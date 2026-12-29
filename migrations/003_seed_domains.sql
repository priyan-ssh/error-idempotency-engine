INSERT INTO Domains (name, description, shape_version)
VALUES ('default', 'Default domain for unclassified incidents', 'v1')
ON CONFLICT (name) DO NOTHING;
