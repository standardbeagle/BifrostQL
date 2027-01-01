import os, grpc
import bifrostql_pb2 as pb
import bifrostql_pb2_grpc as rpc

channel = grpc.insecure_channel("localhost:5090")
orders = rpc.BifrostQueryStub(channel)
west = [("authorization", "Bearer " + os.environ["WEST"])]

open_orders = pb.ListordersRequest(
    filter='{"status": {"_eq": "open"}}', order_by="id")
for row in orders.Listorders(open_orders, metadata=west).rows:
    print(row.id)
