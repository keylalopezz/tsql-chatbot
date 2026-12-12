-- Vistas de apoyo, equivalentes a las de la base TSQL original.

CREATE OR REPLACE VIEW sales.ordervalues AS
SELECT o.orderid, o.custid, o.empid, o.shipperid, o.orderdate, o.requireddate, o.shippeddate,
       sum(od.qty)::integer                                          AS qty,
       sum(od.qty * od.unitprice * (1 - od.discount))::numeric(12,2) AS val
FROM sales.orders AS o
JOIN sales.orderdetails AS od ON od.orderid = o.orderid
GROUP BY o.orderid, o.custid, o.empid, o.shipperid, o.orderdate, o.requireddate, o.shippeddate;
COMMENT ON VIEW sales.ordervalues IS 'Una fila por orden con su cantidad total (qty) y su valor neto con descuento (val)';

CREATE OR REPLACE VIEW sales.custorders AS
SELECT o.custid, date_trunc('month', o.orderdate)::date AS ordermonth, sum(od.qty)::integer AS qty
FROM sales.orders AS o
JOIN sales.orderdetails AS od ON od.orderid = o.orderid
GROUP BY o.custid, date_trunc('month', o.orderdate);
COMMENT ON VIEW sales.custorders IS 'Cantidad pedida por cliente y mes';
