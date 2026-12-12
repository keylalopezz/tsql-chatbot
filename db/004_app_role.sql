-- Rol con el que se conecta la app. Es la última barrera de seguridad:
-- aunque el modelo de IA generara algo peligroso, este usuario no puede
-- crear, alterar ni borrar tablas, y no puede modificar a los empleados.
-- Uso: psql -v app_password='...' -f db/004_app_role.sql

SELECT format('CREATE ROLE chatbot_app LOGIN PASSWORD %L', :'app_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'chatbot_app') \gexec
SELECT format('ALTER ROLE chatbot_app LOGIN PASSWORD %L', :'app_password') \gexec

ALTER ROLE chatbot_app SET statement_timeout = '5s';
ALTER ROLE chatbot_app SET idle_in_transaction_session_timeout = '10s';

REVOKE ALL ON SCHEMA public FROM chatbot_app;
GRANT USAGE ON SCHEMA hr, production, sales TO chatbot_app;

-- Lectura de todo
GRANT SELECT ON ALL TABLES IN SCHEMA hr, production, sales TO chatbot_app;

-- Escritura solo en catálogo y ventas (hr queda de solo lectura)
GRANT INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA production, sales TO chatbot_app;
REVOKE INSERT, UPDATE, DELETE ON sales.ordervalues, sales.custorders FROM chatbot_app;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA production, sales TO chatbot_app;
